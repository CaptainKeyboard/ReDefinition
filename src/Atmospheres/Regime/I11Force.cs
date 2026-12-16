using System;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;

namespace ReDefinition.Atmospheres.Regime
{
    // THE FORCED REGIMES OF I11 (S0-PLAN P20 Out "I11-Force on the generator"; P2-v4 6 I11 "I11-Force(body, centre, radius, UT0, UT1 or open,
    // kind, intensity) ... wind, w, rain, cells and cover stay consistent"; P9-v4 3.9 T6 "forced Ns + Sc regime (radius 200 km) east of KSC;
    // a single-genus cumulus regime ... FAILS IF the regime's cover is missed by > 5 % absolute").
    // Inside the radius the smooth radial weight blends RH, w and the forced decoupling state. The same weight mixes the
    // diagnosed level fractions and the free deep state before the common genus split and overlap (D-P21D-6/8).
    // The intensity is the requested total cover. The input line P(x) = Dry + x (Wet - Dry), x in [0, 1], is solved by bisection so the
    // diagnosis gives that cover at the force centre (total cover rises with x). A cover beyond the regime's reach (x = 1) is NOT forced
    // past the diagnosis: the force is Reachable false and reports the cover it reaches (a single-genus regime can be limited by the
    // diagnosis' own rules, e.g. Cu only where the boundary layer is decoupled).
    // Twins: RegimeTexel (C# double, optional force set) and the regime kernel (_RegForce, I1Regime.cginc RegApplyForces).
    // NOT in this force (named in P20B-REPORT): the RDF's trajectories and rasters stay unforced (the force acts at the diagnosis' inputs,
    // not inside the skeleton catalogue); system-type forces (a forced cyclone or TC in the catalogue) and the wind-scale factor of P10 A7.
    internal enum I11RegimeKind
    {
        // nimbostratus over a stratocumulus layer: mid ascent at the Ns rule's full share, the low level wetter than the mid level
        NsSc = 0,
        // cumulus alone: the low level inside the Cu rule's moisture window, mid and high dry (no deep convection, no mid / high cloud)
        CumulusAlone = 1,
    }

    internal sealed class I11Force
    {
        internal const int MaxForces = 2;
        // [CLAUDE] the weight 1 inside EdgeShare x radius, smoothstep to 0 at the radius (P9 T6: no cover jump > 10 % over one F3 cell)
        internal const double EdgeShare = 0.5;
        // the closure's onset: the ratio where Wood and Field's closure gives 2 % cover, B - atanh(0.96) / A (derived from RegimeReference)
        internal static readonly double ClosureOnset = RegimeReference.ClosureB - 0.5 * Math.Log((1.0 + 0.96) / (1.0 - 0.96)) / RegimeReference.ClosureA;

        internal I11RegimeKind Kind;
        internal double LatRad, LonRad, RadiusM, Ut0, Ut1 = double.NaN;
        internal double Cover;
        // the solved inputs (reference w in m/s; RH 0..1), the solved x and what the diagnosis gives at the centre
        internal double RhLow, RhMid, RhHigh, WLowE, WMidE, WHighE, X, ReachedCover;
        internal bool Reachable;

        // THE FORCED BOUNDARY-LAYER STATE (P21C): the decoupled share D the regime sets (a diagnosis input like RH and w): Ns + Sc is a coupled
        // stratiform regime (0), cumulus alone a decoupled one (1)
        internal double ForcedDecoupled { get { return Kind == I11RegimeKind.CumulusAlone ? 1.0 : 0.0; } }

        // THE FORCED DEEP-CONVECTIVE STATE (D-P21C-8; P21C-R7-CHECK (b)): both regimes are regimes WITHOUT free deep convection (P9 T6: a
        // forced Ns + Sc state; a single-genus cumulus regime), so the diagnosis' free deep drive `deep` is forced to 0 with the force's
        // weight, the same sequential blend as D: deep = deep_n (1 - w) + v. Without it the Ns + Sc core held free Cb 0.20 + anvil 0.30
        // (its column RH 0.93 is far above the deep-convection trigger's cap) and the ramp carried that term through the trigger's kink.
        internal double ForcedDeep { get { return 0.0; } }

        internal bool Active(double ut) { return ut >= Ut0 && (double.IsNaN(Ut1) || ut <= Ut1); }

        // the regime's input line [CLAUDE: the dry and wet ends of each regime, chosen from the diagnosis' own thresholds (RegimeReference)]
        internal void Inputs(double x, out double rhL, out double rhM, out double rhH, out double wL, out double wM, out double wH)
        {
            x = Math.Max(0.0, Math.Min(1.0, x));
            switch (Kind)
            {
                case I11RegimeKind.NsSc:
                    // RH low ClosureOnset -> 1, RH mid ClosureOnset -> ClosureOnset + 0.6 (1 - ClosureOnset): fM < fL, so Ns = fM and Sc + St =
                    // fL - fM; mid ascent 2 x WNsE (the Ns and sheet shares saturated), no high cloud
                    // P21C: the low RDF RH is lifted along the mixed layer before the closure, so the low line starts at BlMoistLo (dry)
                    rhL = RegimeReference.BlMoistLo + x * (1.0 - RegimeReference.BlMoistLo);
                    rhM = ClosureOnset + x * 0.6 * (1.0 - ClosureOnset);
                    rhH = 0.0;
                    wL = 0.0;
                    wM = 2.0 * RegimeReference.WNsE;
                    wH = 0.0;
                    return;
                default:
                    // RH low from dry (BlMoistLo) to saturation; the regime's BOUNDARY LAYER IS FORCED DECOUPLED (ForcedDecoupled 1: the
                    // cumulus share of the low cloud is the diagnosis' decoupled share, P21C), mid and high dry (the column RH, and with it the
                    // deep-convection trigger, as low as the moist boundary layer allows; D-P21C-5 (A)), no ascent
                    rhL = RegimeReference.BlMoistLo + x * (1.0 - RegimeReference.BlMoistLo);
                    rhM = 0.0;
                    rhH = 0.0;
                    wL = 0.0;
                    wM = 0.0;
                    wH = 0.0;
                    return;
            }
        }

        // the radial weight at (lat, lon) on a sphere of radius bodyRadiusM
        internal double Weight(double latRad, double lonRad, double bodyRadiusM)
        {
            double c = Math.Sin(latRad) * Math.Sin(LatRad) + Math.Cos(latRad) * Math.Cos(LatRad) * Math.Cos(lonRad - LonRad);
            double d = Math.Acos(Math.Max(-1.0, Math.Min(1.0, c))) * bodyRadiusM;
            return 1.0 - RegimeDiagnosis.Smooth(EdgeShare * RadiusM, RadiusM, d);
        }

        // SOLVES x for the requested Cover at the force centre from the snapshot at Ut0 (the diagnosis with the forced inputs; 40 bisection
        // steps); sets the inputs, X, ReachedCover and Reachable
        internal void Solve(Skeleton.Skeleton sk, SkeletonSnapshot snap, double lvBodyM)
        {
            var scratch = new SkeletonSample();
            var rec = new I1Record();
            Func<double, double> cover = x =>
            {
                ApplyX(x);
                RegimeTexel.Diagnose(sk, snap, LatRad, LonRad, 0.0, 0.0, 0.0, scratch, rec, lvBodyM, null, new[] { this });
                return rec["total_cover"];
            };
            double top = cover(1.0);
            if (top < Cover)
            {
                Reachable = false;
                X = 1.0;
                ReachedCover = top;
                ApplyX(1.0);
                return;
            }
            double lo = 0.0, hi = 1.0;
            for (int i = 0; i < 40; i++)
            {
                double m = 0.5 * (lo + hi);
                if (cover(m) < Cover) lo = m;
                else hi = m;
            }
            X = 0.5 * (lo + hi);
            ReachedCover = cover(X);
            Reachable = true;
        }

        private void ApplyX(double x)
        {
            double a, b, c, d, e, f;
            Inputs(x, out a, out b, out c, out d, out e, out f);
            RhLow = a;
            RhMid = b;
            RhHigh = c;
            WLowE = d;
            WMidE = e;
            WHighE = f;
        }

        // THE BLEND of the diagnosis' inputs by the active forces at (lat, lon, ut), in force order (C# twin of RegApplyForces): RH per level
        // and the skeleton's w per level (body m/s = reference x WFactor); the forced decoupled share as (dValue, dWeight): the diagnosis'
        // D becomes D (1 - dWeight) + dValue, the same sequential blend as the RH (one force: dValue = D_f g, dWeight = g)
        internal static void Apply(I11Force[] forces, SkeletonBody body, double latRad, double lonRad, double ut, ref double rhL, ref double rhM,
            ref double rhH, SkeletonSample s)
        {
            double dv = 0.0, dw = 0.0;
            Apply(forces, body, latRad, lonRad, ut, ref rhL, ref rhM, ref rhH, s, ref dv, ref dw);
        }

        internal static void Apply(I11Force[] forces, SkeletonBody body, double latRad, double lonRad, double ut, ref double rhL, ref double rhM,
            ref double rhH, SkeletonSample s, ref double dValue, ref double dWeight)
        {
            double ev = 0.0, ew = 0.0;
            Apply(forces, body, latRad, lonRad, ut, ref rhL, ref rhM, ref rhH, s, ref dValue, ref dWeight, ref ev, ref ew);
        }

        // The individual weights are needed for the non-linear closure at each endpoint (MaxForces = 2).
        internal struct Blend
        {
            internal double NaturalLow, NaturalMid, NaturalHigh;
            internal I11Force[] Forces;
            internal double Weight0, Weight1;
        }

        // the same with the forced deep-convective state (deepValue, deepWeight): the diagnosis' deep drive becomes deep (1 - deepWeight) +
        // deepValue (ForcedDeep)
        internal static Blend Apply(I11Force[] forces, SkeletonBody body, double latRad, double lonRad, double ut, ref double rhL, ref double rhM,
            ref double rhH, SkeletonSample s, ref double dValue, ref double dWeight, ref double deepValue, ref double deepWeight)
        {
            if (forces == null) return default(Blend);
            var blend = new Blend { NaturalLow = rhL, NaturalMid = rhM, NaturalHigh = rhH, Forces = forces };
            double wf = body.WFactor > 0.0 ? body.WFactor : 1.0;
            for (int k = 0; k < forces.Length && k < MaxForces; k++)
            {
                I11Force f = forces[k];
                if (f == null || !f.Active(ut)) continue;
                double g = f.Weight(latRad, lonRad, body.RadiusM);
                if (!(g > 0.0)) continue;
                if (k == 0) blend.Weight0 = g;
                else blend.Weight1 = g;
                rhL += (f.RhLow - rhL) * g;
                rhM += (f.RhMid - rhM) * g;
                rhH += (f.RhHigh - rhH) * g;
                s.W[0] += (f.WLowE * wf - s.W[0]) * g;
                s.W[1] += (f.WMidE * wf - s.W[1]) * g;
                s.W[2] += (f.WHighE * wf - s.W[2]) * g;
                dValue = dValue * (1.0 - g) + f.ForcedDecoupled * g;
                dWeight = 1.0 - (1.0 - dWeight) * (1.0 - g);
                deepValue = deepValue * (1.0 - g) + f.ForcedDeep * g;
                deepWeight = 1.0 - (1.0 - deepWeight) * (1.0 - g);
            }
            return blend;
        }
    }
}
