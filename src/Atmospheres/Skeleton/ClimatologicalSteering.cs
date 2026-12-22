using System;
using ReDefinition.Atmospheres.Advection;

namespace ReDefinition.Atmospheres.Skeleton
{
    // THE CLIMATOLOGICAL STEERING WIND (PRE-P18 step 2 and 2a; P2-v4 4.0 point 1 "TRACK = integral of the climatological steering field from
    // birth"; I1 motion contract P2 310-315 "the SKELETON steering wind"). It holds NO transient system (a track never depends on another
    // system's track) and is a pure function of the position only (the seasons move the belts and the birth latitudes, not the steering:
    // Claude, named; Kerbin has no obliquity anyway).
    // FAMILY RULE (PRE-P18 2a, open point 1, Claude's choice): a RIGID STORM-TRACK PATTERN SPEED plus a uniform poleward drift. Poleward of
    // RigidBandHiDeg the eastward wind is Omega_p R cos(lat) (one angular speed for every latitude of the band: systems of one hemisphere keep
    // their longitude separation, as the old family's one angular speed per hemisphere did, Generator.cs:317-325) and the northward drift is
    // the same speed at every latitude of the band (latitude separations are kept up to the polar fade). The occupancy test then runs on an
    // analytic reference drift that equals the tracks inside the band (SkeletonCatalogue.ReferenceDrift). Equatorward of RigidBandLoDeg the
    // trades steer westward with a poleward drift (tropical cyclones, MCS); between the two a smooth blend.
    // Body speeds = reference speeds x s_t / s_h (P2 3).
    internal sealed class ClimatologicalSteering : ISteeringWind
    {
        private readonly double radius, omegaP, trade, poleDrift, tropicDrift, bound;
        // the body's dynamics reference table (D-MOD-1 G1)
        private readonly DynamicsReferenceTable T;

        internal ClimatologicalSteering(SkeletonBody b)
        {
            T = b.Ref;
            radius = b.RadiusM;
            double jet = T.JetLatDeg * SkeletonUnits.Deg;
            // the pattern angular speed: StormSteerE (reference) at the jet latitude = the body's level-2 climatological westerly there
            // (GENERATOR-DESIGN 5.1 (E'), SkeletonBody.StormSteerE, the sourced rows of D-GF-123)
            omegaP = b.BodySpeed(b.StormSteerE) / (radius * Math.Cos(jet));
            trade = b.BodySpeed(T.TradeSteerE);
            poleDrift = b.BodySpeed(T.PoleDriftE);
            tropicDrift = b.BodySpeed(T.TropicDriftE);
            bound = ComputeBound();
        }

        // the storm-track pattern speed (rad/s, eastward)
        internal double PatternOmega { get { return omegaP; } }
        // the band's poleward drift (m/s)
        internal double PoleDriftMs { get { return poleDrift; } }

        private static double SmoothStep(double a, double b, double x)
        {
            double t = (x - a) / (b - a);
            if (t <= 0.0) return 0.0;
            if (t >= 1.0) return 1.0;
            return t * t * (3.0 - 2.0 * t);
        }

        // east and north (m/s) at latitude lat (rad)
        internal void AtLatitude(double lat, out double east, out double north)
        {
            double la = lat < 0.0 ? -lat : lat, d = la / SkeletonUnits.Deg;
            double wm = SmoothStep(T.RigidBandLoDeg, T.RigidBandHiDeg, d);
            double wt = 1.0 - wm;
            double c = Math.Cos(lat);
            east = omegaP * radius * c * wm - trade * wt;
            double pole = 1.0 - SmoothStep(T.PolarFadeLoDeg, T.PolarFadeHiDeg, d);
            double v = poleDrift * wm * pole + tropicDrift * wt * SmoothStep(0.0, 5.0, d);
            north = lat < 0.0 ? -v : v;
        }

        public void Velocity(Vec3d p, double ut, out double eastMs, out double northMs)
        {
            double lat = Math.Atan2(p.Z, Math.Sqrt(p.X * p.X + p.Y * p.Y));
            AtLatitude(lat, out eastMs, out northMs);
        }

        public double GradientBound { get { return bound; } }

        // |grad u| bound (1/s): on a 0.05 degree latitude grid the meridional derivatives of both components plus the frame terms
        // |u| tan(lat) / R and |v| tan(lat) / R (the zonal field has no longitude derivative), the largest sum x 1.5 (Claude's margin).
        private double ComputeBound()
        {
            double best = 0.0, h = 0.05 * SkeletonUnits.Deg;
            for (double d = 0.0; d <= 89.9; d += 0.05)
            {
                double lat = d * SkeletonUnits.Deg;
                double e0, n0, e1, n1;
                AtLatitude(lat, out e0, out n0);
                AtLatitude(lat + h, out e1, out n1);
                double g = (Math.Abs(e1 - e0) + Math.Abs(n1 - n0)) / (h * radius)
                           + (Math.Abs(e0) + Math.Abs(n0)) * Math.Abs(Math.Tan(lat)) / radius;
                if (g > best) best = g;
            }
            return 1.5 * best;
        }
    }
}
