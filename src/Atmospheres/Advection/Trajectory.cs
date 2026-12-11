using System;

namespace ReDefinition.Atmospheres.Advection
{
    // THE ONE DISPLACEMENT DEFINITION (P10-v4 2.5; INTEGRATION C5; DECISIONS D8): D(x0; t0, t1) = X(t1) - x0, X the trajectory of the
    // group's steering wind u_g through x0 at t0, computed by RK2 with substeps h <= min(300 s, 0.1 / |grad u_g|). Every mode of Advect()
    // (map, object, camera point) is this integral; only where it starts and how it is stored differ.
    // RK2 form (Claude): the midpoint rule on the sphere. k1 = u(p, t); p_m = exp_p(k1 h / 2); k2 = u(p_m, t + h / 2), parallel-transported
    // from p_m to p along their great circle; p' = exp_p(k2 h). Exact for a wind along a great circle.
    // The step times are t0 + k h (never accumulated), so the same (p, t0, t1, n) gives the same bits in any order and any process step.
    internal static class Trajectory
    {
        internal const double MaxStepSeconds = 300.0;
        internal const double GradientStepFactor = 0.1;

        // the largest substep (s) for a wind: min(300 s, 0.1 / |grad u|)
        internal static double StepLimit(ISteeringWind w)
        {
            double g = w.GradientBound;
            if (!(g > 0.0) || double.IsInfinity(g)) return MaxStepSeconds;
            return Math.Min(MaxStepSeconds, GradientStepFactor / g);
        }

        // the substep count for a span (s): the smallest n with |span| / n <= hMax (0 for no span)
        internal static int Substeps(double span, double hMax)
        {
            double a = Math.Abs(span);
            if (a == 0.0) return 0;
            double n = Math.Ceiling(a / hMax);
            if (n < 1.0) n = 1.0;
            if (n > int.MaxValue) throw new ArgumentOutOfRangeException("span", "span " + span + " s needs more than int.MaxValue substeps");
            return (int)n;
        }

        internal static Vec3d Wind(ISteeringWind w, Vec3d p, double t)
        {
            double e, n;
            w.Velocity(p, t, out e, out n);
            return Sphere.Tangent(p, e, n);
        }

        // One RK2 midpoint step of length h from (p, t).
        internal static Vec3d Step(ISteeringWind w, double r, Vec3d p, double t, double h)
        {
            Vec3d k1 = Wind(w, p, t);
            Vec3d pm = Sphere.Move(p, k1, 0.5 * h, r);
            Vec3d k2 = Wind(w, pm, t + 0.5 * h);
            // k2 is tangent at p_m: carried back to p by parallel transport along the great circle (the rotation p_m -> p); a projection
            // would shorten it by cos(angle) (relative error 2.8e-5 per step at 30 m/s, 3 m over 3 600 s: measured, P16 report)
            return Sphere.Move(p, Sphere.Carry(pm, p, k2), h, r);
        }

        // X(t1) of the trajectory through p at t0, in n equal substeps (t1 < t0 integrates backward). n 0: p.
        internal static Vec3d Integrate(ISteeringWind w, double r, Vec3d p, double t0, double t1, int n)
        {
            if (n <= 0 || t1 == t0) return p;
            double h = (t1 - t0) / n;
            for (int k = 0; k < n; k++)
                p = Step(w, r, p, t0 + k * h, h);
            return p;
        }

        // The same integral with the times given as ages relative to an origin (a phase start t_p): from origin + a0 to origin + a1 in n equal
        // substeps of h = (a1 - a0) / n, step k at origin + (a0 + k h). The step length and the step times inside the phase are formed from
        // the ages, so a phase of the same age does the same arithmetic at UT 1e9 s as near 0 (time reduced in double, P10-v4 2.5).
        internal static Vec3d IntegrateAges(ISteeringWind w, double r, Vec3d p, double origin, double a0, double a1, int n)
        {
            if (n <= 0 || a1 == a0) return p;
            double h = (a1 - a0) / n;
            for (int k = 0; k < n; k++)
                p = Step(w, r, p, origin + (a0 + k * h), h);
            return p;
        }

        // X(t1) with the substep rule of the wind.
        internal static Vec3d Integrate(ISteeringWind w, double r, Vec3d p, double t0, double t1)
        {
            return Integrate(w, r, p, t0, t1, Substeps(t1 - t0, StepLimit(w)));
        }
    }
}
