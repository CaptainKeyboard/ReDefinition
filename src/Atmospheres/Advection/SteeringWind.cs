using System;

namespace ReDefinition.Atmospheres.Advection
{
    // THE STEERING WIND u_g OF ONE GROUP (P10-v4 2.5 "ONE DISPLACEMENT DEFINITION": I1's wind at the group's height, time-interpolated by
    // I1's contract; in the warp tier W the skeleton's steering wind; G-OBJ: the skeleton steering wind at the entity's steering height).
    // Advect() integrates whatever wind it is given; it holds no wind of its own. The implementations must be pure functions of (p, ut):
    // no state, no cache that changes a value (the A1 purity harness catches a counter, P10-v4 T1a / A1).
    internal interface ISteeringWind
    {
        // the wind toward east and north (m/s) at unit position p (body-fixed frame, Sphere) at game time ut (s)
        void Velocity(Vec3d p, double ut, out double eastMs, out double northMs);

        // an upper bound of |grad u| (1/s) over the body and all times; sets the RK2 substep rule h <= min(300 s, 0.1 / bound)
        double GradientBound { get; }
    }

    // THE S0 STUB BAND WIND: one wind per group, the same east and north components everywhere (the stand-in the field slice uses today,
    // DensityFieldSlice.SetWind: Cu 7 m/s Earth toward 70 deg, Sc 5 m/s toward 330 deg, scaled by the sheet). It stands in for I1's band
    // wind until P20 supplies I1 and for the skeleton steering wind until P18; Advect() does not change when those replace it.
    // Its gradient on the sphere is the frame's turning, about speed / r; near the poles it grows with tan(latitude), which the stub does
    // not use (the S0 place is near the equator; StubPlace).
    internal sealed class UniformBandWind : ISteeringWind
    {
        private readonly double east, north, bound;

        internal UniformBandWind(double eastMs, double northMs, double bodyRadiusM)
        {
            east = eastMs;
            north = northMs;
            bound = Math.Sqrt(eastMs * eastMs + northMs * northMs) / bodyRadiusM;
        }

        // speed (m/s) toward the compass direction towardDeg (0 north, 90 east), as DensityFieldSlice.SetWind
        internal static UniformBandWind Toward(double speedMs, double towardDeg, double bodyRadiusM)
        {
            double a = towardDeg * Math.PI / 180.0;
            return new UniformBandWind(speedMs * Math.Sin(a), speedMs * Math.Cos(a), bodyRadiusM);
        }

        public void Velocity(Vec3d p, double ut, out double eastMs, out double northMs)
        {
            eastMs = east;
            northMs = north;
        }

        public double GradientBound { get { return bound; } }
    }
}
