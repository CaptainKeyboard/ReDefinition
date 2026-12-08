using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // One dome of a cloud unit as the volume fill reads it: an ellipsoid of radius R round (X, Y, Z), stretched upward by Vs and sheared
    // sideways by (ShX, ShY) metres per metre of height. Remnant = a decaying remnant (filled into the remnant field, ragged by noise).
    internal struct UnitSphere
    {
        public double X, Y, Z, R, Vs, ShX, ShY;
        public bool Remnant;
    }

    // THE CUMULUS UNIT (AKTUELLER-PLAN E1, G1, G6, G7; PRUEFPROTOKOLL 759): a tree of domes. One main turret (a tower of domes when the
    // unit is large), lower shoulders round it, bulges on bulges down to the smallest; the whole drawn upward by the depth law and leaning
    // downwind; or, with a share of 0.4, a decaying remnant lifted off the base. The port of gen5.py generate()'s unit() and its caller
    // (the same draws in the same order; the numbers differ only because the stream is SplitMix64, not numpy's).
    internal static class CumulusUnit
    {
        // The values the build takes (row 759; G1).
        internal const double MainTower = 0.45;          // the main turret's radius over the unit's
        internal const double Shoulders = 0.6;           // the shoulders' size factor (on 0.62 of the unit's radius)
        internal const double Lean = 0.9;                // metres sideways per metre up, drawn log-normal with a spread of 0.5
        internal const double LeanScatter = 0.6;         // radians of scatter round the common direction
        internal const double DomeShear = 1.0;           // every dome leans with its unit
        internal const double RemnantShare = 0.4;
        // Bulges are made on every dome larger than this (gen5.py: 1.25 cells of 40 m, the grid the values were calibrated on).
        internal const double SmallestParent = 50.0;

        // The depth law (row 759, G1): depth = min(80 m x (r / 85 m)^1.75, 2.8 r, base to lid); the domes' heights are stretched by
        // Vs = depth / (1.75 r), held to 0.3 .. 4.
        internal static double VerticalScale(double r, double baseM, double lidM)
        {
            double depth = Math.Min(Math.Min(80.0 * Math.Pow(r / 85.0, 1.75), 2.8 * r), lidM - baseM);
            return Math.Max(0.3, Math.Min(4.0, depth / (1.75 * r)));
        }

        // The domes of one unit at (cx, cy) with radius r between the base and the lid. shearDir: the direction (radians from +x) the
        // tops lean toward. Returns whether the unit reaches the upper fifth of base to lid (a tower that carries an anvil).
        internal static bool Build(ref UnitRandom rng, double cx, double cy, double r, double baseM, double lidM, double shearDir, List<UnitSphere> output)
        {
            if (rng.Next() < RemnantShare)
            {
                double zb = baseM + rng.Next() * 0.9 * Math.Min(r * 6.0, lidM - baseM - 100.0);
                output.Add(new UnitSphere { X = cx, Y = cy, Z = zb + 0.5 * r, R = 0.9 * r, Vs = 1.0, Remnant = true });
                double ox = rng.Normal(0.0, 0.6 * r), oy = rng.Normal(0.0, 0.6 * r);
                output.Add(new UnitSphere { X = cx + ox, Y = cy + oy, Z = zb + 0.4 * r, R = 0.7 * r, Vs = 1.0, Remnant = true });
                return false;
            }
            var domes = new List<Dome>(64);
            Domes(ref rng, cx, cy, r, baseM, domes);
            double vs = VerticalScale(r, baseM, lidM);
            double ls = Lean * Math.Exp(0.5 * rng.Normal());
            double la = shearDir + LeanScatter * rng.Normal();
            double lx = ls * Math.Cos(la), ly = ls * Math.Sin(la);
            double top = double.NegativeInfinity;
            foreach (Dome d in domes)
            {
                double h = (d.Z - baseM) * vs;
                output.Add(new UnitSphere { X = d.X + lx * h, Y = d.Y + ly * h, Z = baseM + h, R = d.R, Vs = vs, ShX = DomeShear * lx, ShY = DomeShear * ly });
                top = Math.Max(top, d.Z + d.R);
            }
            return baseM + (top - baseM) * vs > lidM - 0.2 * (lidM - baseM);
        }

        private struct Dome { public double X, Y, Z, R; }

        // gen5.py unit(): the domes before the depth law and the lean.
        private static void Domes(ref UnitRandom rng, double cx, double cy, double r, double zb, List<Dome> sph)
        {
            int nSh = r < 120.0 ? 0 : (r < 250.0 ? 2 : 7);
            for (int i = 0; i <= nSh; i++)
            {
                double rr = r * (nSh > 0 ? (i == 0 ? MainTower : 0.62 * Shoulders) : 1.0) * (i == 0 ? 1.0 : rng.Uniform(0.38, 0.8));
                double a = rng.Next() * 6.283;
                double d = i == 0 ? 0.0 : 1.05 * r * Math.Sqrt(rng.Uniform(0.15, 1.0));
                var t = new Dome { X = cx + d * Math.Cos(a), Y = cy + d * Math.Sin(a), Z = zb + rr * rng.Uniform(0.55, 0.9), R = rr };
                sph.Add(t);
                int stack = i == 0 ? (r > 250.0 ? 2 : (r > 120.0 ? 1 : 0)) : (rng.Next() < 0.3 ? 1 : 0);
                for (int k = 0; k < stack; k++)
                {
                    double nx = rng.Normal(0.0, 0.14 * rr), ny = rng.Normal(0.0, 0.14 * rr);
                    t = new Dome { X = t.X + nx, Y = t.Y + ny, Z = t.Z + 0.9 * t.R, R = 0.76 * t.R };
                    sph.Add(t);
                }
            }
            int start = 0, end = sph.Count;
            while (end > start)
            {
                double largest = 0.0;
                for (int i = start; i < end; i++) largest = Math.Max(largest, sph[i].R);
                if (!(largest > SmallestParent)) break;
                for (int i = start; i < end; i++)
                {
                    Dome s = sph[i];
                    if (s.R < SmallestParent) continue;
                    int n = rng.Integer(5, 8);
                    for (int b = 0; b < n; b++)
                    {
                        double th = Math.Acos(rng.Uniform(0.15, 1.0)), ph = rng.Next() * 6.283;
                        double rr = s.R * rng.Uniform(0.36, 0.56), dd = s.R * rng.Uniform(0.62, 0.86);
                        sph.Add(new Dome { X = s.X + dd * Math.Sin(th) * Math.Cos(ph), Y = s.Y + dd * Math.Sin(th) * Math.Sin(ph), Z = Math.Max(s.Z + dd * Math.Cos(th), zb + 0.3 * rr), R = rr });
                    }
                }
                start = end; end = sph.Count;
            }
        }
    }
}
