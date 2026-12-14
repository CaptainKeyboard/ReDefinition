using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // P1-v3 2.2 (C10): which length a single cumulus' width follows. Mesoscale cell spacing, street wavelength and every organised pattern
    // follow s_h under both rules; heights follow s_v under both.
    internal enum WidthRule
    {
        // W-h: single cumulus widths follow s_h (each convective cloud stretched vertically by s_h / s_v).
        Horizontal = 0,
        // W-v: single cumulus width and height follow s_v (an isotropically scaled real cumulus).
        Vertical = 1,
    }

    // The two vertical scales S0 renders side by side (D9-FREEZE-1, provisional until D9-FREEZE-2): s_v 3.0 with W-h is the default,
    // s_v 3.5 with W-v the switch. One parameter, same code (R32).
    // FS13 (2) (S0-PLAN FS13, FEATURE-PLAN 12 "TWO SCALES"): the product is W-v s_v 3.5 (ScaleSheet.ProductVariant); W-v s_v 2.0 rides as a
    // knob (the GPU pictures choose between 3.5 and 2.0); W-h s_v 3.0 stays for the before pictures.
    internal enum VerticalScaleVariant
    {
        WidthHorizontalSv30 = 0,
        WidthVerticalSv35 = 1,
        WidthVerticalSv20 = 2,
    }

    // The material an extinction belongs to (C9, D9-TEXT): only cloud material is scaled; fog, rain and snow keep real extinction so
    // visibility lengths stay real and the near/far precipitation handover matches.
    internal enum ExtinctionMedium
    {
        CloudMaterial,
        Fog,
        Rain,
        Snow,
    }

    // The dynamics reference of a body (P1-v3 2.8): no solid surface -> Jupiter; no ocean and surface pressure below 30 kPa -> Mars; else
    // Earth. Venus is never a dynamics reference.
    internal enum DynamicsReference
    {
        Earth = 0,
        Mars = 1,
        Jupiter = 2,
    }

    internal static class DynamicsReferences
    {
        // The P1-v3 2.8 threshold ([VERIFY in WP3] there; applies to the dynamics rule only).
        internal const double MarsPressureLimitKpa = 30.0;

        internal static DynamicsReference For(bool hasSolidSurface, bool hasOcean, double surfacePressureKpa)
        {
            if (!hasSolidSurface)
                return DynamicsReference.Jupiter;
            if (!hasOcean && surfacePressureKpa < MarsPressureLimitKpa)
                return DynamicsReference.Mars;
            return DynamicsReference.Earth;
        }

        // Volumetric mean radius (m), NASA NSSDCA fact sheets (WP3A-SOURCES 6; P1-v3 2.1).
        internal static double RadiusM(DynamicsReference reference)
        {
            switch (reference)
            {
                case DynamicsReference.Mars: return 3389500.0;
                case DynamicsReference.Jupiter: return 69911000.0;
                default: return 6371000.0;
            }
        }

        // Sidereal rotation period (s), NASA NSSDCA fact sheets in hours x 3600 (WP3A-SOURCES 6: Earth 23.9345 h, Mars 24.6229 h,
        // Jupiter 9.9250 h System III).
        internal static double SiderealDayS(DynamicsReference reference)
        {
            switch (reference)
            {
                case DynamicsReference.Mars: return 24.6229 * 3600.0;
                case DynamicsReference.Jupiter: return 9.9250 * 3600.0;
                default: return 23.9345 * 3600.0;
            }
        }
    }

    // The scale sheet of a body (P1-v3 2.1, 2.2, 2.5; D9 with its 12-04 amendment; C9, C10, C12; D9-FREEZE-1; D9-TEXT): every factor is
    // a ratio >= 1 or a rate ratio, reference / body. Pure and immutable; values outside the legal ranges of P1-v3 section 5 are clamped
    // and named in Clamped.
    internal sealed class ScaleSheet
    {
        internal const double ShMin = 1.0, ShMax = 100.0, StMin = 0.05, StMax = 50.0;

        // Enters the weather definition (WeatherDefinitionPart): every kind height and deck level is z_ref / s_v (H-geo, D9-WP2 P-2).
        internal const string DeckRule = "H-geo";

        // s_h: horizontal lengths of systems and organised patterns (R_dynref / R_body).
        internal readonly double Sh;
        // s_v: heights, deck levels, cloud-material extinction (E-a).
        internal readonly double Sv;
        // s_t: weather systems and the daily cycle (Omega_body / Omega_dynref, sidereal).
        internal readonly double St;
        // s_tc: cell-internal evolution of single convective cells (default 1 = real time; legal [1, s_t]).
        internal readonly double Stc;
        internal readonly WidthRule Width;
        internal readonly DynamicsReference Reference;
        // Names of the fields that were clamped into their legal range, comma separated; empty when none.
        internal readonly string Clamped;

        internal ScaleSheet(double sh, double sv, double st, double stc, WidthRule width, DynamicsReference reference)
        {
            if (double.IsNaN(sh) || double.IsNaN(sv) || double.IsNaN(st) || double.IsNaN(stc))
                throw new ArgumentException("A scale factor is NaN.");
            var clamped = new List<string>();
            Sh = Clamp(sh, ShMin, ShMax, "s_h", clamped);
            Sv = Clamp(sv, 1.0, Sh, "s_v", clamped);
            St = Clamp(st, StMin, StMax, "s_t", clamped);
            // [1, s_t] is empty for a body that rotates slower than its reference (s_t < 1): s_tc then stays 1, real time.
            Stc = Clamp(stc, 1.0, Math.Max(1.0, St), "s_tc", clamped);
            Width = width;
            Reference = reference;
            Clamped = string.Join(", ", clamped.ToArray());
        }

        // The home body's sheet (FlightGlobals.GetHomeBody() supplies the facts; no body name): s_h and s_t from its radius and sidereal
        // day against its dynamics reference, s_v and the width rule from the S0 variant (D9-FREEZE-1 freezes the home body only; other
        // bodies' s_v is not frozen and has no sheet here), s_tc 1 unless overridden.
        internal static ScaleSheet ForHomeBody(double radiusM, double siderealDayS, bool hasSolidSurface, bool hasOcean, double surfacePressureKpa,
            VerticalScaleVariant variant, double stc = 1.0)
        {
            return ForBody(radiusM, siderealDayS, hasSolidSurface, hasOcean, surfacePressureKpa, VerticalScale(variant), WidthRuleOf(variant), stc);
        }

        // Any body's sheet (D-MOD-1 G4): s_h and s_t from its facts against its dynamics reference, s_v and the width rule from the body's
        // I6 record (BodyWeather.SheetOf), s_tc 1 unless overridden.
        internal static ScaleSheet ForBody(double radiusM, double siderealDayS, bool hasSolidSurface, bool hasOcean, double surfacePressureKpa,
            double sv, WidthRule width, double stc = 1.0)
        {
            DynamicsReference reference = DynamicsReferences.For(hasSolidSurface, hasOcean, surfacePressureKpa);
            return new ScaleSheet(HorizontalScale(reference, radiusM), sv, TimeScale(reference, siderealDayS), stc, width, reference);
        }

        // s_h = R_dynref / R_body x k_h (k_h = 1).
        internal static double HorizontalScale(DynamicsReference reference, double bodyRadiusM)
        {
            if (!(bodyRadiusM > 0.0))
                throw new ArgumentOutOfRangeException("bodyRadiusM");
            return DynamicsReferences.RadiusM(reference) / bodyRadiusM;
        }

        // s_t = Omega_body / Omega_dynref = sidereal day of the reference / sidereal day of the body.
        internal static double TimeScale(DynamicsReference reference, double bodySiderealDayS)
        {
            if (!(Math.Abs(bodySiderealDayS) > 0.0))
                throw new ArgumentOutOfRangeException("bodySiderealDayS");
            return DynamicsReferences.SiderealDayS(reference) / Math.Abs(bodySiderealDayS);
        }

        // The product's variant (FS13 (2)): one value switch for every field the host and the CPU twin build.
        internal const VerticalScaleVariant ProductVariant = VerticalScaleVariant.WidthVerticalSv35;

        internal static double VerticalScale(VerticalScaleVariant variant)
        {
            switch (variant)
            {
                case VerticalScaleVariant.WidthVerticalSv35: return 3.5;
                case VerticalScaleVariant.WidthVerticalSv20: return 2.0;
                default: return 3.0;
            }
        }

        internal static WidthRule WidthRuleOf(VerticalScaleVariant variant)
        {
            return variant == VerticalScaleVariant.WidthHorizontalSv30 ? WidthRule.Horizontal : WidthRule.Vertical;
        }

        // Height on the body (m) of a reference height: every kind height and deck level (H-geo).
        internal double BodyHeightM(double referenceHeightM)
        {
            return referenceHeightM / Sv;
        }

        // Reference height (m) of a body height: what the reference column is evaluated at (terrain: h_eff x s_v).
        internal double ReferenceHeightM(double bodyHeightM)
        {
            return bodyHeightM * Sv;
        }

        // Organised horizontal lengths: system sizes, mesoscale cell spacing, street wavelength (C10).
        internal double OrganisedLengthM(double referenceLengthM)
        {
            return referenceLengthM / Sh;
        }

        // Single cumulus width by the width rule.
        internal double SingleCellWidthM(double referenceWidthM)
        {
            return referenceWidthM / (Width == WidthRule.Vertical ? Sv : Sh);
        }

        // Single cumulus height (both rules).
        internal double SingleCellHeightM(double referenceHeightM)
        {
            return referenceHeightM / Sv;
        }

        // Times of weather systems, organised convection and synoptic evolution: body seconds = reference seconds / s_t.
        internal double SystemTimeS(double referenceSeconds)
        {
            return referenceSeconds / St;
        }

        // Times of cell-internal evolution: body seconds = reference seconds / s_tc.
        internal double CellTimeS(double referenceSeconds)
        {
            return referenceSeconds / Stc;
        }

        // Translation speeds of systems: U_body = U_ref x s_t / s_h (keeps U / (f L)).
        internal double SystemSpeedMs(double referenceSpeedMs)
        {
            return referenceSpeedMs * St / Sh;
        }

        // The factor on a reference extinction (D9-TEXT rule E-a for cloud material; C9: media unscaled).
        internal double ExtinctionScale(ExtinctionMedium medium)
        {
            return medium == ExtinctionMedium.CloudMaterial ? Sv : 1.0;
        }

        // sigma on the body (1/m) of a reference extinction sigma_ref (1/m).
        internal double ExtinctionPerM(double referenceExtinctionPerM, ExtinctionMedium medium)
        {
            return referenceExtinctionPerM * ExtinctionScale(medium);
        }

        private static double Clamp(double value, double min, double max, string name, List<string> clamped)
        {
            if (value < min)
            {
                clamped.Add(name);
                return min;
            }
            if (value > max)
            {
                clamped.Add(name);
                return max;
            }
            return value;
        }
    }
}
