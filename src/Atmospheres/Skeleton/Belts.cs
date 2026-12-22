using System;
using AtmoSim.Core;

namespace ReDefinition.Atmospheres.Skeleton
{
    // THE BELTS (S0-PLAN P18 Out "belts"; P2-v4 3 "belts ... are the dynamicsReference's by construction (Earth equinox: ITCZ at the equator,
    // subtropical highs ~30 deg, storm tracks ~45-50 deg)"). Ported from the old generator's BeltTerms and subtropical highs [OLD
    // Generator.cs:1646-1713, 629-687, 246-276], with the PRE-P18 changes: reference-equivalent latitudes and wave speeds; the ITCZ cluster
    // modulation itczM (stamped slanted sine patches, Generator.cs:1691-1712) is DROPPED (in S0 the ITCZ's structure comes from the MCS
    // catalogue only, PRE-P18 C5); the subsolar (tidally locked) branch is not ported (Earth reference only). Pure functions of (body, seed,
    // place, UT); the wave phases come from counter-based hashes of the seed.
    internal static class Belts
    {
        // the belt's meander amplitudes (rad; sum 3 deg) and width modulation (GEN-1 item 4). The literals in PackedSkeleton.cs,
        // RdfSkeleton.cginc and I1Regime.cginc are pinned to these by P18SkeletonTests.TheTwinCopiesCarryTheBeltAndClipConstants.
        internal const double Meander0 = 0.0198, Meander1 = 0.0148, Meander2 = 0.0105, Meander3 = 0.0073;
        internal const double WidthWave0 = 0.154, WidthWave1 = 0.096, WidthMin = 0.8, WidthMax = 1.25;
        // the subtropical descent's width modulation about the table's SubWidth2 (generator audit 2026-12-21 #12): the old literal
        // 0.0256 (1.4 + 0.5 sin) [OLD Generator.cs:1664] is SubWidth2 (1 + 0.5 / 1.4 sin) with SubWidth2 = 0.0256 x 1.4. Pinned in the
        // twins (PackedSkeleton.cs, RdfSkeleton.cginc, I1Regime.cginc) by P18SkeletonTests.TheTwinCopiesCarryTheBeltAndClipConstants.
        internal const double SubWidthWave = 0.357142857;

        // The belt terms at a place and time: belt = the ITCZ's presence 0..1; sub = the subtropical descent 0..1 (zonal belt and highs).
        internal static void At(SkeletonBody b, double latRad, double lonRad, double ut, out double belt, out double sub)
        {
            double dLag = b.DeclinationLag(ut);
            double itczLat = b.Ref.ItczSeasonFactor * dLag;
            double la = latRad < 0.0 ? -latRad : latRad;
            double moist = b.WaterAt(latRad, lonRad);
            double beltLat = latRad - itczLat;
            double beltW2 = b.Ref.BeltWidth2, subOff = 0.0, subW2 = b.Ref.SubWidth2;
            // the belt meanders (four travelling waves, up to 3 degrees in sum) and shifts toward the summer hemisphere over land (monsoon);
            // the dry zone meanders too [OLD Generator.cs:1656-1672]. GEN-1 item 4 (GENERATOR-DESIGN rev 3, 5.4 minimal A): the old 9.1-degree
            // meander sum (0.060 + 0.045 + 0.032 + 0.022 rad) scaled by 0.3293 to 3 degrees, the width modulation 0.55-1.6 narrowed to
            // 0.8-1.25 (amplitudes x 0.25 / 0.65) [CLAUDE]. The literals are the same in PackedSkeleton.cs, RdfSkeleton.cginc and I1Regime.cginc.
            double dl = beltLat < 0.0 ? -beltLat : beltLat;
            if (dl < 0.9)
            {
                double mer = Meander0 * DMath.Sin(lonRad + Phase(b, 0, ut)) + Meander1 * DMath.Sin(2.0 * lonRad + Phase(b, 1, ut))
                             + Meander2 * DMath.Sin(3.0 * lonRad + Phase(b, 2, ut)) + Meander3 * DMath.Sin(4.0 * lonRad + Phase(b, 3, ut));
                beltLat -= mer + 0.9 * itczLat * (1.0 - moist);
                double wm = DMath.Clamp(1.0 + WidthWave0 * DMath.Sin(3.0 * lonRad + Phase(b, 11, ut)) + WidthWave1 * DMath.Sin(5.0 * lonRad + Phase(b, 4, ut)),
                    WidthMin, WidthMax);
                beltW2 = b.Ref.BeltWidth2 * wm * wm;
            }
            else beltLat = 9.0;
            if (la < 1.3)
            {
                subOff = 0.08 * DMath.Sin(2.0 * lonRad + Phase(b, 8, ut)) + 0.06 * DMath.Sin(3.0 * lonRad + Phase(b, 9, ut)) + 0.04 * DMath.Sin(5.0 * lonRad + Phase(b, 10, ut));
                subW2 = b.Ref.SubWidth2 * (1.0 + SubWidthWave * DMath.Sin(4.0 * lonRad + Phase(b, 12, ut)));
            }
            belt = DMath.Exp(-(beltLat * beltLat) / beltW2);
            double e1 = b.Ref.SubtropicalLatDeg * SkeletonUnits.Deg + subOff;
            sub = DMath.Exp(-((la - e1) * (la - e1)) / subW2);
            // the subtropical descent is the cells of the highs over the oceans, not a zonal belt [OLD Generator.cs:1680-1682]
            sub = DMath.Max(0.4 * sub, HighsAt(b, latRad, lonRad, dLag));
        }

        // The wave numbers of the belt's travelling waves [OLD Generator.cs:164] (a function: no static array)
        private static int WaveK(int k)
        {
            switch (k)
            {
                case 0: return 1;
                case 1: return 2;
                case 2: return 3;
                case 3: return 4;
                case 4: return 5;
                case 8: return 2;
                case 9: return 3;
                case 10: return 5;
                case 11: return 3;
                default: return 4;
            }
        }

        // The phase (rad) of travelling wave k at ut: a seeded phase and a seeded reference speed of 3 to 9 m/s, westward for the belt waves
        // and either way for the dry-zone waves [OLD Generator.cs:264-275], the speed converted to the body (U = U_E s_t / s_h).
        // The angle k x speed x ut / R is reduced in double; at UT 1e9 s it is ~1e5 rad, 1e-11 rad absolute rounding.
        internal static double Phase(SkeletonBody b, int k, double ut)
        {
            ulong hq = Hash.Of(b.Seed, 0, 0, 33);
            double u = Hash.Draw(hq, k), v = Hash.Draw(hq, 40 + k);
            double speed = b.BodySpeed(b.Ref.BeltWaveSpeedMinE + b.Ref.BeltWaveSpeedSpanE * v);
            if (k >= 8 && u > 0.5) speed = -speed;
            double a = WaveK(k) * speed * ut / b.RadiusM;
            a -= DMath.TwoPi * DMath.Floor(a / DMath.TwoPi);
            return DMath.TwoPi * u + a;
        }

        // The latitude (rad, signed) of the subtropical highs of hemisphere hs (+1 / -1) [OLD Generator.cs:677]
        internal static double HighLatitude(SkeletonBody b, int hs, double dLag)
        {
            return hs * (b.Ref.SubtropicalLatDeg * SkeletonUnits.Deg + b.Ref.BeltSeasonFactor * hs * dLag);
        }

        // The highs' descent ellipses [OLD Generator.cs:668-687]: semi-axes 0.35 of the 30-degree circumference over their number, and 0.45 of
        // that across; the maximum 0.3 of the semi-axis east of the centre. Both hemispheres at the signed latitude (no step at the equator).
        internal static double HighsAt(SkeletonBody b, double latRad, double lonRad, double dLag)
        {
            int nh = b.Ref.SubtropicalHighsPerHemisphere;
            double a = b.RadiusM;
            double ax = HighSemiAxisM(b), ay = 0.45 * ax;
            double sum = 0.0;
            for (int hemi = 0; hemi < 2; hemi++)
            {
                double latH = HighLatitude(b, hemi == 0 ? 1 : -1, dLag);
                for (int k = 0; k < nh; k++)
                {
                    double dx = DMath.WrapPi(lonRad - b.HighLongitudes[hemi * nh + k]) * a * DMath.Cos(latRad) - 0.3 * ax;
                    double dy = (latRad - latH) * a;
                    double e = dx * dx / (ax * ax) + dy * dy / (ay * ay);
                    if (e < 9.0) sum += DMath.Exp(-e);
                }
            }
            return sum > 1.0 ? 1.0 : sum;
        }

        internal static double HighSemiAxisM(SkeletonBody b)
        {
            return 0.35 * DMath.TwoPi * b.RadiusM * DMath.Cos(b.Ref.SubtropicalLatDeg * SkeletonUnits.Deg) / b.Ref.SubtropicalHighsPerHemisphere;
        }

        // The storm-track jet latitude (rad, positive) of hemisphere hs at ut [OLD Generator.cs:285]
        internal static double JetLatitude(SkeletonBody b, int hs, double ut)
        {
            return b.Ref.JetLatDeg * SkeletonUnits.Deg + b.Ref.BeltSeasonFactor * hs * b.DeclinationLag(ut);
        }

        // The hemisphere's winter weight 0..1 at ut [OLD Generator.cs:375]: the lagged declination over the BODY's obliquity, 1 at the
        // hemisphere's solstice on any tilt (audit 2026-12-21 G3 #9: the old divisor 0.4084 was Earth's 23.4 deg)
        internal static double Winter(SkeletonBody b, int hs, double ut)
        {
            if (b.ObliquityRad == 0.0) return 0.0;
            return DMath.Clamp(-hs * b.DeclinationLag(ut) / b.ObliquityRad, 0.0, 1.0);
        }
    }
}
