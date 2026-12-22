using AtmoSim.Core;

namespace ReDefinition.Atmospheres.Skeleton
{
    // THE SYSTEMS' OWN WIND (PRE-P18 C6, the PV-blob flow without the climatological rows): the pieces Skeleton.Sample adds to the rows, and
    // At, which composes the same pieces at a place. ONE definition: Sample calls AddTemplate / AddHigh / Balanced and TropicalCyclones.Evaluate
    // itself (inside its own loops, which also evaluate the w terms); At calls the same functions in the same order. ClimateWindRows takes the
    // systems' climatological mean of At's FINAL wind (after the saturation, the friction turn and the TC) out of the sourced rows (D-GF-134).
    internal static class SystemWinds
    {
        // one template's pressure gradient (Pa per body metre) at wind levels 1-3 (tilted west by CycloneLevelTilt, weighted CycloneLevelAmp)
        // and level 0 (level 1's untilted pattern, weight 1); lap1 and p: level 1's Laplacian and pressure
        internal static void AddTemplate(DynamicsReferenceTable T, in CycloneTemplate t, double sinLat, double cosLat, double lonRad, double[] ge,
            double[] gn, ref double lap1, ref double p1)
        {
            for (int k = 1; k < 4; k++)
            {
                double p, de, dn, lap;
                double shift = T.CycloneLevelTilt(k) * t.L;
                if (!CycloneTemplates.Pressure(t, sinLat, cosLat, lonRad, shift, out p, out de, out dn, out lap)) continue;
                double f = T.CycloneLevelAmp(k);
                ge[k] += f * de;
                gn[k] += f * dn;
                if (k == 1)
                {
                    // levels 0 and 1 share the untilted pattern
                    ge[0] += de;
                    gn[0] += dn;
                    lap1 += lap;
                    p1 += p;
                }
            }
        }

        // an elliptical Gaussian high (Pa) in the local east / north plane about the system (equirectangular, as the old highs)
        internal static void HighPressure(SkeletonBody b, SkeletonSystem s, double latRad, double lonRad, ref double p, ref double ge, ref double gn,
            ref double lap, out double weight)
        {
            double a = b.RadiusM;
            double dx = DMath.WrapPi(lonRad - s.LonRad) * a * DMath.Cos(latRad), dy = (latRad - s.LatRad) * a;
            double ax2 = s.AxisEastM * s.AxisEastM, ay2 = s.AxisNorthM * s.AxisNorthM;
            double e = dx * dx / ax2 + dy * dy / ay2;
            weight = 0.0;
            if (e >= Skeleton.HighCut) return;
            // P19 round 2 (smooth wind): the compact C1 Gaussian (CycloneTemplates.CompactGauss) instead of the hard cut at e 16
            double g, g1, g2;
            CycloneTemplates.CompactGauss(e, Skeleton.HighCut, out g, out g1, out g2);
            weight = g;
            double amp = s.PressurePa * s.Window;
            p += amp * g;
            ge += amp * g1 * 2.0 * dx / ax2;
            gn += amp * g1 * 2.0 * dy / ay2;
            lap += amp * (g2 * (4.0 * dx * dx / (ax2 * ax2) + 4.0 * dy * dy / (ay2 * ay2)) + g1 * (2.0 / ax2 + 2.0 / ay2));
        }

        // a high's gradient at the four wind levels (weighted HighLevelAmp); false out of its reach
        internal static bool AddHigh(SkeletonBody b, DynamicsReferenceTable T, SkeletonSystem s, double latRad, double lonRad, double[] ge, double[] gn,
            ref double p, ref double lap1, out double weight)
        {
            double hp = 0.0, he = 0.0, hn = 0.0, hl = 0.0;
            HighPressure(b, s, latRad, lonRad, ref hp, ref he, ref hn, ref hl, out weight);
            if (!(weight > 0.0)) return false;
            p += hp;
            lap1 += hl;
            for (int k = 0; k < 4; k++)
            {
                double f = T.HighLevelAmp(k);
                ge[k] += f * he;
                gn[k] += f * hn;
            }
            return true;
        }

        // the balanced wind (reference m/s) of a body pressure gradient at level k: geostrophic with the old Coriolis cap, the saturation at
        // SaturationJetFactor x JetSpeedE, the surface friction turn and speed at level 0 [OLD Generator.cs:1340-1356]
        internal static void Balanced(SkeletonBody b, DynamicsReferenceTable T, int k, double geK, double gnK, double sinLat, int hs, out double ug,
            out double vg)
        {
            double fCap = 2.0 * T.OmegaE * DMath.Sin(T.CoriolisCapDeg * SkeletonUnits.Deg);
            double f0 = 2.0 * T.OmegaE * sinLat;
            // [OLD Generator.cs:1343] f / (f^2 + f_cap^2): 1/f away from the equator, 0 at it
            double fe = f0 / (f0 * f0 + fCap * fCap);
            double rho = T.AirDensityE;
            double vsat = T.SaturationJetFactor * T.JetSpeedE;
            // reference gradient: Pa per reference metre = body gradient / s_h
            double gE = geK / b.Sh, gN = gnK / b.Sh;
            ug = -gN / rho * fe;
            vg = gE / rho * fe;
            double vgm = DMath.Sqrt(ug * ug + vg * vg);
            if (vgm > 1e-9)
            {
                double sc = vsat * DMath.Tanh(vgm / vsat) / vgm;
                ug *= sc;
                vg *= sc;
            }
            if (k == 0)
            {
                double tr = T.FrictionTurnDeg * SkeletonUnits.Deg, cr = DMath.Cos(tr), sr = DMath.Sin(tr);
                double us = T.FrictionSpeed * (cr * ug - hs * sr * vg), vs = T.FrictionSpeed * (hs * sr * ug + cr * vg);
                ug = us;
                vg = vs;
            }
        }

        // THE SYSTEMS' FINAL WIND (body m/s) at the four wind levels at a place: the TCs' Holland vortices plus the balanced wind of the summed
        // template and high gradients, as Skeleton.Sample adds them to the rows. sc: the caller's scratch (cleared here)
        internal sealed class Scratch
        {
            internal readonly double[] E = new double[4], N = new double[4], Ge = new double[4], Gn = new double[4], WTc = new double[3];
        }

        internal static void At(SkeletonBody b, SkeletonSnapshot snap, double latRad, double lonRad, Scratch sc)
        {
            DynamicsReferenceTable T = b.Ref;
            System.Array.Clear(sc.E, 0, 4);
            System.Array.Clear(sc.N, 0, 4);
            System.Array.Clear(sc.Ge, 0, 4);
            System.Array.Clear(sc.Gn, 0, 4);
            double sinLat = DMath.Sin(latRad), cosLat = DMath.Cos(latRad);
            double lap1 = 0.0, p = 0.0, w;
            CycloneTemplate[] t = snap.Templates;
            for (int i = 0; i < t.Length; i++)
            {
                if (!CycloneTemplates.InReach(t[i], sinLat, cosLat, lonRad)) continue;
                AddTemplate(T, t[i], sinLat, cosLat, lonRad, sc.Ge, sc.Gn, ref lap1, ref p);
            }
            foreach (SkeletonSystem s in snap.Systems)
            {
                if (s.Kind == SystemKind.SubtropicalHigh || s.Kind == SystemKind.MigratoryHigh)
                    AddHigh(b, T, s, latRad, lonRad, sc.Ge, sc.Gn, ref p, ref lap1, out w);
                else if (s.Kind == SystemKind.TropicalCyclone)
                {
                    double r, bearing, gamma;
                    if (!TropicalCyclones.Polar(s.Tc, b.RadiusM, sinLat, cosLat, lonRad, out r, out bearing, out gamma)) continue;
                    TropicalCyclones.Evaluate(b, s.Tc, sinLat, cosLat, lonRad, sc.WTc, sc.E, sc.N);
                }
            }
            int hs = latRad < 0.0 ? -1 : 1;
            for (int k = 0; k < 4; k++)
            {
                double ug, vg;
                Balanced(b, T, k, sc.Ge[k], sc.Gn[k], sinLat, hs, out ug, out vg);
                sc.E[k] += b.BodySpeed(ug);
                sc.N[k] += b.BodySpeed(vg);
            }
        }
    }
}
