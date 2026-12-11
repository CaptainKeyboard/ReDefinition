using System;

namespace ReDefinition.Atmospheres.Advection
{
    // A vector in double (body-fixed frame of P16's Advect(); positions are unit vectors, tangent vectors in m/s or m).
    internal struct Vec3d
    {
        internal double X, Y, Z;

        internal Vec3d(double x, double y, double z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public static Vec3d operator +(Vec3d a, Vec3d b) { return new Vec3d(a.X + b.X, a.Y + b.Y, a.Z + b.Z); }
        public static Vec3d operator -(Vec3d a, Vec3d b) { return new Vec3d(a.X - b.X, a.Y - b.Y, a.Z - b.Z); }
        public static Vec3d operator -(Vec3d a) { return new Vec3d(-a.X, -a.Y, -a.Z); }
        public static Vec3d operator *(Vec3d a, double s) { return new Vec3d(a.X * s, a.Y * s, a.Z * s); }
        public static Vec3d operator *(double s, Vec3d a) { return new Vec3d(a.X * s, a.Y * s, a.Z * s); }

        internal static double Dot(Vec3d a, Vec3d b) { return a.X * b.X + a.Y * b.Y + a.Z * b.Z; }

        internal static Vec3d Cross(Vec3d a, Vec3d b)
        {
            return new Vec3d(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        }

        internal double Length { get { return Math.Sqrt(X * X + Y * Y + Z * Z); } }

        internal Vec3d Normalized()
        {
            double l = Length;
            return l > 0.0 ? new Vec3d(X / l, Y / l, Z / l) : this;
        }

        internal bool IsFinite
        {
            get { return !(double.IsNaN(X) || double.IsInfinity(X) || double.IsNaN(Y) || double.IsInfinity(Y) || double.IsNaN(Z) || double.IsInfinity(Z)); }
        }
    }

    // THE SPHERE OF ONE BODY (P16): positions are unit vectors in the body-fixed frame, +Z the north pole axis, +X longitude 0 on the
    // equator, +Y longitude 90 deg east. Winds are given toward east and north (m/s); a tangent vector in metres or m/s is a Vec3d orthogonal
    // to the position. Every operation is a fixed sequence of double operations (no state), so a result is a pure function of its inputs.
    internal static class Sphere
    {
        internal static Vec3d FromLatLon(double latDeg, double lonDeg)
        {
            double la = latDeg * Math.PI / 180.0, lo = lonDeg * Math.PI / 180.0;
            double c = Math.Cos(la);
            return new Vec3d(c * Math.Cos(lo), c * Math.Sin(lo), Math.Sin(la));
        }

        internal static void ToLatLon(Vec3d p, out double latDeg, out double lonDeg)
        {
            latDeg = Math.Atan2(p.Z, Math.Sqrt(p.X * p.X + p.Y * p.Y)) * 180.0 / Math.PI;
            lonDeg = Math.Atan2(p.Y, p.X) * 180.0 / Math.PI;
        }

        // The local east unit vector at p (Z x p normalised). At a pole (p on the axis) east is +Y, so the frame is defined everywhere.
        internal static Vec3d East(Vec3d p)
        {
            double r = Math.Sqrt(p.X * p.X + p.Y * p.Y);
            return r > 1e-12 ? new Vec3d(-p.Y / r, p.X / r, 0.0) : new Vec3d(0.0, 1.0, 0.0);
        }

        internal static Vec3d North(Vec3d p)
        {
            return Vec3d.Cross(p, East(p));
        }

        // A tangent vector at p from east and north components.
        internal static Vec3d Tangent(Vec3d p, double east, double north)
        {
            return East(p) * east + North(p) * north;
        }

        internal static void ToEastNorth(Vec3d p, Vec3d v, out double east, out double north)
        {
            east = Vec3d.Dot(v, East(p));
            north = Vec3d.Dot(v, North(p));
        }

        // v with its component along p removed (p unit).
        internal static Vec3d Project(Vec3d p, Vec3d v)
        {
            return v - p * Vec3d.Dot(p, v);
        }

        // The point reached from p by moving along the tangent v (m/s, projected onto p's tangent plane) for dt seconds on a sphere of
        // radius r: the exponential map, i.e. along the great circle, arc length |v| dt.
        internal static Vec3d Move(Vec3d p, Vec3d v, double dt, double r)
        {
            Vec3d t = Project(p, v);
            double speed = t.Length;
            if (speed == 0.0 || dt == 0.0) return p;
            double a = speed * dt / r;
            Vec3d d = t * (1.0 / speed);
            return (p * Math.Cos(a) + d * Math.Sin(a)).Normalized();
        }

        // The tangent vector at p pointing to q, of length r x the angle between them (metres on the sphere): the logarithm map.
        internal static Vec3d Log(Vec3d p, Vec3d q, double r)
        {
            double c = Vec3d.Dot(p, q);
            Vec3d w = q - p * c;
            double s = w.Length;
            if (s == 0.0) return new Vec3d(0.0, 0.0, 0.0);
            double a = Math.Atan2(s, c);
            return w * (a * r / s);
        }

        // Great-circle distance in metres.
        internal static double Distance(Vec3d p, Vec3d q, double r)
        {
            return Math.Atan2(Vec3d.Cross(p, q).Length, Vec3d.Dot(p, q)) * r;
        }

        // Rodrigues' rotation of v about the unit axis k by angle a (right-handed).
        internal static Vec3d Rotate(Vec3d v, Vec3d k, double a)
        {
            double c = Math.Cos(a), s = Math.Sin(a);
            return v * c + Vec3d.Cross(k, v) * s + k * (Vec3d.Dot(k, v) * (1.0 - c));
        }

        // The rotation that carries unit vector a to unit vector b along their great circle, applied to v. a == b: v unchanged.
        internal static Vec3d Carry(Vec3d a, Vec3d b, Vec3d v)
        {
            Vec3d k = Vec3d.Cross(a, b);
            double s = k.Length;
            if (s == 0.0) return v;
            return Rotate(v, k * (1.0 / s), Math.Atan2(s, Vec3d.Dot(a, b)));
        }
    }
}
