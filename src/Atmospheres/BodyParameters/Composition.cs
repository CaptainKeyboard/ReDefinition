using System;

namespace ReDefinition.Atmospheres.BodyParameters
{
    // THE COMPOSITION ANALOGUE OF A BODY (D-MOD-1 G3; P1-v3 2.8 "two references per body, compositionAnalogue (particles, condensable
    // species) and dynamicsReference (circulation)"; I6 "references"). Rule from the facts only [SRC-plan: P1-v3 2.8, thresholds "VERIFY in
    // WP3" there]: no solid surface -> Jupiter; p_s > 300 kPa and T_s > 350 K -> Venus; no ocean and p_s < 30 kPa -> Mars; T_s < 120 K ->
    // Titan; else Earth. Stock: Kerbin Earth, Laythe Earth, Eve Venus, Duna Mars, Jool Jupiter.
    internal enum CompositionAnalogue
    {
        Earth = 0,
        Venus = 1,
        Mars = 2,
        Jupiter = 3,
        Titan = 4,
    }

    internal static class CompositionAnalogues
    {
        internal const double VenusPressureKpa = 300.0, VenusTemperatureK = 350.0, MarsPressureKpa = 30.0, TitanTemperatureK = 120.0;

        // meanSurfaceK: the area-weighted mean of the game's daily-mean sea-level temperature (SurfaceTemperatureProfile)
        internal static CompositionAnalogue For(bool hasSolidSurface, bool hasOcean, double surfacePressureKpa, double meanSurfaceK)
        {
            if (!hasSolidSurface) return CompositionAnalogue.Jupiter;
            if (surfacePressureKpa > VenusPressureKpa && meanSurfaceK > VenusTemperatureK) return CompositionAnalogue.Venus;
            if (!hasOcean && surfacePressureKpa < MarsPressureKpa) return CompositionAnalogue.Mars;
            if (meanSurfaceK < TitanTemperatureK) return CompositionAnalogue.Titan;
            return CompositionAnalogue.Earth;
        }

        // the area-weighted (cos latitude) mean of a surface temperature profile (K)
        internal static double MeanSurfaceK(SurfaceTemperatureProfile p)
        {
            double sum = 0.0, w = 0.0;
            for (double latDeg = -89.5; latDeg < 90.0; latDeg += 1.0)
            {
                double c = Math.Cos(latDeg * Math.PI / 180.0);
                sum += c * p.At(latDeg);
                w += c;
            }
            return sum / w;
        }
    }

    // the condensing species of a composition (P2-v4 R33 "condensable species per particle class from the compositionAnalogue")
    internal enum CondensableSpecies
    {
        Water = 0,
        SulfuricAcid = 1,
        Ammonia = 2,
        Methane = 3,
    }

    // where the condensable comes from (P2-v4 R33 "source surface evaporation or deep upwelling at a reference level")
    internal enum CondensableSource
    {
        SurfaceEvaporation = 0,
        DeepUpwelling = 1,
    }

    // THE PARTICLE CLASS of the generator's clouds (I2 "particle class", P1-v3 2.7 one table per class): the I1 record carries it as one byte
    // (I1Layout.ParticleClassOffset, the first of the stride's two pad bytes). Water = 0 (liquid / ice / mixed by the column, as today).
    internal enum ParticleClass : byte
    {
        Water = 0,
        SulfuricAcid = 1,
        Dust = 2,
        AmmoniaIce = 3,
        MethaneIce = 4,
    }

    // THE CONDENSABLE RECORD (D-MOD-1 G3; audit G3 "Clausius-Clapeyron e_s(T) = e0 exp(L / R_v (1/T0 - 1/T)) with L, molar mass, T0, e0;
    // phase-change temperature; source mode"). The generator's saturation law is the Magnus form e_s = A exp(B (T - T0) / (T - T0 + C)), a
    // fit of the Clausius-Clapeyron curve (water: Bolton 1980); its parameters live here, so the water path reads the same numbers as before.
    // HasValues false: the species is named but its numbers come with F10 (the generator refuses such a body, BodyWeather.Refusal).
    internal sealed class Condensable
    {
        internal readonly CondensableSpecies Species;
        internal readonly ParticleClass Class;
        internal readonly CondensableSource Source;
        internal readonly bool HasValues;
        // molar mass (kg/mol), latent heat (J/kg), specific gas constant R* / M (J/kg K)
        internal readonly double MolarMassKgMol, LatentHeatJKg, GasConstantJKgK;
        // the Clausius-Clapeyron reference point: e0 (hPa) at T0 (K); the phase change (freezing) temperature (K)
        internal readonly double E0Hpa, T0K, PhaseChangeK;
        // the Magnus fit (A hPa, B, C K) about T0
        internal readonly double MagnusAHpa, MagnusB, MagnusCK;
        // epsilon = M_condensable / M_dry air of the composition (the mixing ratio's factor)
        internal readonly double Epsilon;
        // THE ONE SATURATION REFERENCE (P21C-A2 F2): the mixed-phase e_s = alpha e_liquid + (1 - alpha) e_ice, alpha = ((T - IceK) / (MixTopK
        // - IceK))^2 clamped to 0..1, the ice branch a Magnus fit with the same A about T0 (IceMagnusB, IceMagnusCK). Water: ECMWF IFS
        // documentation Cy49r1 Part IV eqs. 7.99 and 7.101, p. 136-137 (T_ice 250.16 K, T_0 273.16 K) and WMO-No. 8 (2018 prelim. ed.) Annex
        // 4.B eq. 4.B.3 (ice: 22.46 / 272.62) [SRC]. A condensable without an ice branch carries its liquid fit there (e_ice = e_liquid).
        internal readonly double IceMagnusB, IceMagnusCK, IceK, MixTopK;

        private Condensable(CondensableSpecies species, ParticleClass cls, CondensableSource source, bool hasValues, double molar, double latent,
            double gas, double e0, double t0, double phase, double a, double b, double c, double eps, double iceB = double.NaN, double iceC = double.NaN,
            double iceK = double.NaN, double mixTopK = double.NaN)
        {
            bool ice = !double.IsNaN(iceB);
            IceMagnusB = ice ? iceB : b;
            IceMagnusCK = ice ? iceC : c;
            IceK = ice ? iceK : t0 - 1.0;
            MixTopK = ice ? mixTopK : t0;
            Species = species;
            Class = cls;
            Source = source;
            HasValues = hasValues;
            MolarMassKgMol = molar;
            LatentHeatJKg = latent;
            GasConstantJKgK = gas;
            E0Hpa = e0;
            T0K = t0;
            PhaseChangeK = phase;
            MagnusAHpa = a;
            MagnusB = b;
            MagnusCK = c;
            Epsilon = eps;
        }

        // WATER [SRC]: molar mass 0.018015 kg/mol (CRC Handbook); L_v 2.5e6 J/kg and R_v 461.5 J/kg K (textbook, Wallace & Hobbs 2006; the
        // former RegimeReference values); e_s(0 C) 6.112 hPa and the Magnus fit 6.112 / 17.67 / 243.5 (Bolton 1980, MWR 108, eq. 10; the
        // former RdfReference values, used below 0 C too, over water); epsilon 0.622 (textbook, Earth air); freezing 273.15 K.
        internal static readonly Condensable Water = new Condensable(CondensableSpecies.Water, ParticleClass.Water, CondensableSource.SurfaceEvaporation,
            true, 0.018015, 2.5e6, 461.5, 6.112, 273.15, 273.15, 6.112, 17.67, 243.5, 0.622, 22.46, 272.62, 250.16, 273.16);

        // a named species without numbers yet (F10 brings them) [CLAUDE: class and source from P1-v3 2.9 / P2-v4 R33, VERIFY with F10]
        internal static Condensable Pending(CondensableSpecies species, ParticleClass cls, CondensableSource source)
        {
            return new Condensable(species, cls, source, false, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN, double.NaN,
                double.NaN, double.NaN, double.NaN);
        }

        // the saturation vapour pressure (hPa) at T (K): the Magnus fit
        internal double SaturationHpa(double tK)
        {
            double tc = tK - T0K;
            return MagnusAHpa * Math.Exp(MagnusB * tc / (tc + MagnusCK));
        }

        // the liquid share of the mixed-phase reference (IFS eq. 7.101)
        internal double LiquidShare(double tK)
        {
            if (tK <= IceK) return 0.0;
            if (tK >= MixTopK) return 1.0;
            double u = (tK - IceK) / (MixTopK - IceK);
            return u * u;
        }

        // THE ONE SATURATION REFERENCE (hPa): alpha e_liquid + (1 - alpha) e_ice (IFS eq. 7.99)
        internal double SaturationRefHpa(double tK)
        {
            double tc = tK - T0K;
            double ew = MagnusAHpa * Math.Exp(MagnusB * tc / (tc + MagnusCK));
            double ei = MagnusAHpa * Math.Exp(IceMagnusB * tc / (tc + IceMagnusCK));
            double a = LiquidShare(tK);
            return a * ew + (1.0 - a) * ei;
        }

        // the float twin (RdfTraceCommon.cginc RdfEsRef)
        internal float SaturationRefHpaF(float tK)
        {
            float tc = tK - (float)T0K;
            float ew = (float)MagnusAHpa * (float)Math.Exp((float)MagnusB * tc / (tc + (float)MagnusCK));
            float ei = (float)MagnusAHpa * (float)Math.Exp((float)IceMagnusB * tc / (tc + (float)IceMagnusCK));
            float u = (tK - (float)IceK) / ((float)MixTopK - (float)IceK);
            u = u < 0f ? 0f : (u > 1f ? 1f : u);
            float a = u * u;
            return a * ew + (1f - a) * ei;
        }

        // the saturation mixing ratio (kg/kg) at T (K) and p (hPa) on the one reference; floor: the denominator's lower bound (hPa)
        internal double MixingRatioRef(double tK, double pHpa, double floor)
        {
            double es = SaturationRefHpa(tK);
            return Epsilon * es / Math.Max(pHpa - (1.0 - Epsilon) * es, floor);
        }

        // the saturation mixing ratio (kg/kg) at T (K) and p (hPa); floor: the denominator's lower bound (hPa)
        internal double MixingRatio(double tK, double pHpa, double floor)
        {
            double es = SaturationHpa(tK);
            return Epsilon * es / Math.Max(pHpa - (1.0 - Epsilon) * es, floor);
        }
    }

    // THE COMPOSITION TABLE of an analogue: its condensable and its air (the regime's moist thermodynamics: g, c_p, R_d, kappa in the
    // reference-equivalent frame). Earth: water and Earth air (the former RegimeReference values, [SRC] textbook: g 9.81, c_p 1004 J/kg K,
    // R_d 287 J/kg K, kappa 0.2857). Venus (H2SO4), Mars (CO2 air), Jupiter (NH3), Titan (CH4): named, no numbers (F10).
    internal sealed class CompositionTable
    {
        internal readonly CompositionAnalogue Analogue;
        internal readonly Condensable Condensable;
        internal readonly bool AirHasValues;
        internal readonly double G, Cp, Rd, Kappa;

        private CompositionTable(CompositionAnalogue analogue, Condensable condensable, bool air, double g, double cp, double rd, double kappa)
        {
            Analogue = analogue;
            Condensable = condensable;
            AirHasValues = air;
            G = g;
            Cp = cp;
            Rd = rd;
            Kappa = kappa;
        }

        internal static readonly CompositionTable Earth = new CompositionTable(CompositionAnalogue.Earth, Condensable.Water, true, 9.81, 1004.0, 287.0, 0.2857);

        internal static CompositionTable For(CompositionAnalogue analogue)
        {
            switch (analogue)
            {
                case CompositionAnalogue.Earth: return Earth;
                case CompositionAnalogue.Venus:
                    return Unvalued(analogue, Condensable.Pending(CondensableSpecies.SulfuricAcid, ParticleClass.SulfuricAcid, CondensableSource.DeepUpwelling));
                case CompositionAnalogue.Mars:
                    // Mars: thin water-ice clouds in a CO2 air; the air has no table yet (dust is a particle class of F2's lifting source)
                    return new CompositionTable(analogue, Condensable.Water, false, double.NaN, double.NaN, double.NaN, double.NaN);
                case CompositionAnalogue.Jupiter:
                    return Unvalued(analogue, Condensable.Pending(CondensableSpecies.Ammonia, ParticleClass.AmmoniaIce, CondensableSource.DeepUpwelling));
                default:
                    return Unvalued(analogue, Condensable.Pending(CondensableSpecies.Methane, ParticleClass.MethaneIce, CondensableSource.SurfaceEvaporation));
            }
        }

        private static CompositionTable Unvalued(CompositionAnalogue analogue, Condensable c)
        {
            return new CompositionTable(analogue, c, false, double.NaN, double.NaN, double.NaN, double.NaN);
        }

        // the generator's refusal of this composition, or null: the S0 generator has the water path only (Bourgouin, wet-bulb, the 10 water
        // genera); any other condensable or an air without numbers is refused by name until F10 brings the values
        internal string Refusal
        {
            get
            {
                if (Condensable.Species != CondensableSpecies.Water)
                    return "condensable " + Condensable.Species + " of the " + Analogue + " composition analogue has no generator values yet (F10)";
                if (!Condensable.HasValues || !AirHasValues)
                    return "the " + Analogue + " composition analogue's air has no generator values yet (F10)";
                return null;
            }
        }
    }
}
