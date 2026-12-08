using System;
using System.Collections.Generic;
using ReDefinition.Atmospheres.BodyParameters;

namespace ReDefinition.Atmospheres.Sites
{
    // THE PAINTED STUB I1 (S0-PLAN P03): scaffolding for the thin path only. Labelled "stub" wherever it appears (S-1, S-2, K1); never used
    // for an acceptance cell, a T1/T0 verdict or M2 (S0-PLAN section 3 PAINTED FIELD, P9 3.9 (b)); P20 replaces it with the generator's I1.
    //
    // Scene (P3-v4 3.4 T1 / WP0 "Cu 30 % and an Sc closed deck", the two scenes side by side, own layout): a region of 40 km (east-west) x
    // 20 km (north-south) centred on StubPlace (50 km due east of the launch pad, over the sea: PQS height about -950 m there,
    // tests/data/recon/dumps/run1-heights-Kerbin.json 1-degree cells at lon -69.5); west patch x in [-20, 0) km: Cu amount 0.3; east patch
    // x in [0, 20) km: closed Sc deck (amount 1). Clear outside. Local frame: StubPlace.ToLocal (east/north metres).
    //
    // Values (reference-equivalent, converted by the scale sheet: heights / s_v (H-geo), cloud extinction x s_v (E-a); phase from the
    // reference column, never game air):
    // - Cu: base 466 m (De Vera et al. 2024 LCL, trade cumulus over the western Pacific); layer top = base + 2 x 284 m (tallest site of the
    //   population, CumulusPopulation); sigma_ref from OPAC CUMA (maritime cumulus: r_eff 12.68 um, LWC 0.44 g m-3) = 0.0520 m-1;
    //   tau_E = sigma_ref x layer depth.
    // - Sc deck: base 690 m (Hahn, Rossow, Warren 2001 Table 3, Sc "alone" over ocean), top 1000 m (Wood and Hartmann 2006, MBL depth
    //   z_i = 1000 m of their MCC scenes); sigma_ref from OPAC Sc (r_eff 4.00 um, LWC 0.092 g m-3) = 0.0345 m-1; tau_E = 10.7.
    // - Boundary-layer depth: the genus layer top (own choice). h_eff = 0 over the sea (the caller passes another value over land).
    internal sealed class StubI1 : IWeatherStateView
    {
        internal const string Label = "stub";

        internal const float CuAmount = 0.3f;
        internal const float DeckAmount = 1f;
        internal const float CuBaseRefM = 466f;
        internal const float DeckBaseRefM = 690f;
        internal const float DeckTopRefM = 1000f;

        // Patch geometry (own values).
        internal const float PatchSideM = 20000f;

        // Seed of the stub's site lattice (own value); the q table is calibrated on a different seed.
        internal const uint Seed = 0x50335354U; // "P03S"

        internal readonly ScaleSheet Sheet;
        internal readonly float HEffM;
        internal readonly GenusRecord Cu;
        internal readonly GenusRecord Sc;

        private readonly WeatherTexel cuTexel;
        private readonly WeatherTexel deckTexel;
        private readonly WeatherTexel clearTexel;

        private StubI1(ScaleSheet sheet, float hEffM, GenusRecord cu, GenusRecord sc)
        {
            Sheet = sheet;
            HEffM = hEffM;
            Cu = cu;
            Sc = sc;
            float lv = CoverUnion.DecorrelationLengthM(sheet);

            cuTexel = new WeatherTexel(WeatherStateSource.PaintedStub) { HEffM = hEffM, BoundaryLayerDepthM = cu.TopM - hEffM };
            cuTexel[Genus.Cu] = cu;
            cuTexel.TotalCover = TotalCover(cuTexel, lv);

            deckTexel = new WeatherTexel(WeatherStateSource.PaintedStub) { HEffM = hEffM, BoundaryLayerDepthM = sc.TopM - hEffM };
            deckTexel[Genus.Sc] = sc;
            deckTexel.TotalCover = TotalCover(deckTexel, lv);

            clearTexel = new WeatherTexel(WeatherStateSource.PaintedStub) { HEffM = hEffM };
        }

        internal bool IsStub { get { return true; } }

        internal WeatherStateSource Source { get { return WeatherStateSource.PaintedStub; } }

        internal double LatitudeDeg { get { return StubPlace.LatitudeDeg; } }

        internal double LongitudeDeg { get { return StubPlace.LongitudeDeg; } }

        internal string ViewData { get { return StubPlace.ViewDataLine; } }

        // Paints the stub for a scale sheet and the reference column at the place (A3; the caller builds it from the game's surface
        // temperature at the place, P01 SurfaceTemperatureProfile). Throws when a painted genus would not be liquid there: the stub's
        // extinction values are liquid-water values. cuAmount replaces the west patch's Cu amount (S0 P04c: the densest stub cover for the
        // list build's cost and memory, 1 = every site active); the scene's default is CuAmount.
        internal static StubI1 Paint(ScaleSheet sheet, ReferenceColumn column, float hEffM = 0f, float cuAmount = CuAmount)
        {
            if (!(cuAmount > 0f && cuAmount <= 1f))
                throw new ArgumentOutOfRangeException("cuAmount");
            if (sheet == null)
                throw new ArgumentNullException("sheet");
            if (column == null)
                throw new ArgumentNullException("column");
            var body = new BodyColumn(column, sheet);
            CumulusPopulation pop = CumulusPopulation.Standard;

            float cuBase = hEffM + (float)sheet.BodyHeightM(CuBaseRefM);
            float cuDepthRef = pop.LayerDepthRefM;
            var cu = new GenusRecord
            {
                Amount = cuAmount,
                BaseM = cuBase,
                TopM = cuBase + (float)sheet.BodyHeightM(cuDepthRef),
                TauE = (float)(CloudMaterial.CumulusMaritimeRefPerM * cuDepthRef),
            };
            var sc = new GenusRecord
            {
                Amount = DeckAmount,
                BaseM = hEffM + (float)sheet.BodyHeightM(DeckBaseRefM),
                TopM = hEffM + (float)sheet.BodyHeightM(DeckTopRefM),
                TauE = (float)(CloudMaterial.StratocumulusRefPerM * (DeckTopRefM - DeckBaseRefM)),
            };
            RequireLiquid(body, cu, "Cu");
            RequireLiquid(body, sc, "Sc");
            return new StubI1(sheet, hEffM, cu, sc);
        }

        private static void RequireLiquid(BodyColumn body, GenusRecord g, string name)
        {
            if (body.PhaseAt(g.BaseM) != CloudPhase.Liquid || body.PhaseAt(g.TopM) != CloudPhase.Liquid)
                throw new InvalidOperationException("stub I1: the reference column makes " + name + " not liquid at " + g.BaseM + "-" + g.TopM +
                                                    " m; the stub carries liquid-water extinction only.");
        }

        private static float TotalCover(WeatherTexel t, float lvM)
        {
            var layers = new List<CoverLayer>();
            foreach (GenusRecord g in t.Genera)
            {
                if (g.Amount > 0f)
                    layers.Add(new CoverLayer(g.Amount, g.BaseM, g.TopM));
            }
            return CoverUnion.ExponentialRandom(layers, lvM);
        }

        internal static bool InCuPatch(double x, double y)
        {
            return x >= -PatchSideM && x < 0.0 && y >= -0.5 * PatchSideM && y < 0.5 * PatchSideM;
        }

        internal static bool InDeckPatch(double x, double y)
        {
            return x >= 0.0 && x < PatchSideM && y >= -0.5 * PatchSideM && y < 0.5 * PatchSideM;
        }

        // The record at a local position (shared instances: read only).
        public WeatherTexel At(double xEastM, double yNorthM)
        {
            if (InCuPatch(xEastM, yNorthM))
                return cuTexel;
            if (InDeckPatch(xEastM, yNorthM))
                return deckTexel;
            return clearTexel;
        }

        // The deck of the east patch with its body extinction (tau_E / depth_ref x s_v).
        internal ScDeck Deck
        {
            get
            {
                float kappa = (float)Sheet.ExtinctionPerM(Sc.TauE / Sheet.ReferenceHeightM(Sc.DepthM), ExtinctionMedium.CloudMaterial);
                return new ScDeck(Sc.BaseM, Sc.TopM, Sc.Amount, kappa);
            }
        }
    }
}
