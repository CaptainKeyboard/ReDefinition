using System;

namespace ReDefinition.Atmospheres
{
    // ITEM 4, STEP 1 (konzepte/4.md section 3 and step 1): the math of the sun transmittance clipmap, pure (no Unity type; the shader and the CPU readback
    // follow it). The map lies in SUN SPACE: an orthographic projection along the direction toward the sun, u and v across it, depth s along the ray
    // from the sun (growing toward the receiver). Levels k = 0..K of N x N texels, texel t_k = t0 x 2^k, each world-anchored (its origin snapped to whole
    // texels) and addressed as a ring buffer, so a moving focus refills only the newly exposed strips. Per layer a texel holds the expected transmittance
    // T_L, the centroid depth d_L of the layer's optical depth and its spread s_L; a receiver at depth d sees the part of the layer before it,
    // T_L^f_L with f_L = saturate((d - d_L) / (2 sqrt(3) s_L) + 0.5): exact for a uniform slab, the moments' best guess otherwise.
    internal static class SunMapMath
    {
        internal const int N = 1024;
        internal const double TexelM = 39.0;
        // The fraction of a level's half-width over which the lookup blends into the next coarser level (konzepte/4.md: the last 20 %).
        internal const double BlendShare = 0.2;

        // The sun-space basis for a unit direction toward the sun: depth axis w = -sun (from the sun toward the ground), u and v across it, right-handed.
        internal static void Basis(double sx, double sy, double sz, out double[] u, out double[] v, out double[] w)
        {
            double n = Math.Sqrt(sx * sx + sy * sy + sz * sz);
            w = new[] { -sx / n, -sy / n, -sz / n };
            // a helper axis not parallel to w
            double[] h = Math.Abs(w[2]) < 0.9 ? new[] { 0.0, 0.0, 1.0 } : new[] { 1.0, 0.0, 0.0 };
            u = Normalize(Cross(h, w));
            v = Cross(w, u);
        }

        // A world point (metres, any frame the basis was made in) in sun space: u, v across the sun, s the depth along it.
        internal static void ToSun(double[] p, double[] u, double[] v, double[] w, out double pu, out double pv, out double ps)
        {
            pu = Dot(p, u); pv = Dot(p, v); ps = Dot(p, w);
        }

        // ITEM 4 STEP 2, THE ANCHOR: the map's plane is fixed in the BODY's frame (the frame the clouds stand still in): through a point P0 (the focus when it
        // was anchored) with the normal n0 = the sun's direction then, and u, v on it. A point p is projected onto the plane along the CURRENT sun s
        // (oblique once s has turned): its texel then moves only as its real shadow moves, height x the sun's turn. Projected from the planet's centre
        // instead, a cloud would cross |p| x omega of sun space, about 175 m/s on Kerbin, and level 0 would be refilled several times a second.
        // depth: the signed distance along the ray from the plane, growing toward the ground (-t for p = q + t s).
        internal sealed class Anchor
        {
            internal readonly double[] P0, N0, U, V;
            internal Anchor(double[] p0, double[] sunToward)
            {
                P0 = (double[])p0.Clone();
                double[] w;
                Basis(sunToward[0], sunToward[1], sunToward[2], out U, out V, out w);
                N0 = new[] { -w[0], -w[1], -w[2] };
            }

            // The point's place on the plane (u, v) and its depth, for the current sun s (unit, toward the sun).
            internal void Project(double[] p, double[] s, out double pu, out double pv, out double depth)
            {
                double[] d = { p[0] - P0[0], p[1] - P0[1], p[2] - P0[2] };
                double t = Dot(d, N0) / Dot(s, N0);
                double[] q = { d[0] - s[0] * t, d[1] - s[1] * t, d[2] - s[2] * t };
                pu = Dot(q, U); pv = Dot(q, V); depth = -t;
            }

            // The angle (rad) the current sun stands from the anchor's normal: the map anchors anew past MaxTurnRad (a cut), as the oblique projection
            // stretches the texels by 1 / cos of it.
            internal double TurnRad(double[] s) { return Math.Acos(Math.Max(-1.0, Math.Min(1.0, Dot(s, N0)))); }
        }

        // The sun's turn after which the map anchors anew (rad): 2 degrees, a stretch of 0.06 %; on Kerbin every 2 minutes of game time at 1x.
        internal const double MaxTurnRad = 2.0 * Math.PI / 180.0;

        internal static double LevelTexelM(int k) { return TexelM * Math.Pow(2.0, k); }

        // The level's origin (its lower-left corner in sun space) for a focus: snapped to whole texels, so the content of a texel never depends on the focus.
        internal static void Origin(int k, double focusU, double focusV, out double ou, out double ov)
        {
            double t = LevelTexelM(k);
            ou = (Math.Floor(focusU / t) - N / 2) * t;
            ov = (Math.Floor(focusV / t) - N / 2) * t;
        }

        // The ring-buffer texel of a sun-space point on level k: world-anchored (floor(u / t) mod N), the same for every focus that holds the point.
        internal static void RingTexel(int k, double pu, double pv, out int ix, out int iy)
        {
            double t = LevelTexelM(k);
            long gx = (long)Math.Floor(pu / t), gy = (long)Math.Floor(pv / t);
            ix = (int)(((gx % N) + N) % N);
            iy = (int)(((gy % N) + N) % N);
        }

        // Whether level k (for a focus) holds the point, and how far inside it lies (1 at the centre, 0 at the edge) as the larger of the two axes' share.
        internal static bool Holds(int k, double focusU, double focusV, double pu, double pv, out double edgeShare)
        {
            double ou, ov;
            Origin(k, focusU, focusV, out ou, out ov);
            double half = 0.5 * N * LevelTexelM(k);
            double cu = ou + half, cv = ov + half;
            double du = Math.Abs(pu - cu) / half, dv = Math.Abs(pv - cv) / half;
            edgeShare = Math.Max(du, dv);
            return edgeShare < 1.0;
        }

        // The level to read for a footprint F (m) at a receiver whose normal stands z' from the sun (cosZ = cos z'): the coarsest of the footprint's level
        // and the finest level holding the point; the weight of the next coarser level (0..1) over the last BlendShare of the level's half-width.
        internal static int Level(double footprintM, double cosZ, double focusU, double focusV, double pu, double pv, int levels, out double blendNext)
        {
            double f = Math.Max(footprintM * Math.Max(cosZ, 0.0), 1e-6);
            int kF = (int)Math.Max(0.0, Math.Floor(Math.Log(f / TexelM, 2.0)));
            int k = Math.Min(kF, levels - 1);
            double edge;
            while (k < levels - 1 && !Holds(k, focusU, focusV, pu, pv, out edge)) k++;
            Holds(k, focusU, focusV, pu, pv, out edge);
            blendNext = k < levels - 1 ? Clamp01((edge - (1.0 - BlendShare)) / BlendShare) : 0.0;
            return k;
        }

        // The moments of one layer along a sun ray, accumulated sample by sample: each sample i at depth s_i with its expected transmittance factor
        // (1 - alpha_i (1 - T_b,i)), the clumpy law (R-I1); its optical depth tau_i = -ln(factor) weights the depth moments.
        internal struct Moments
        {
            internal double T, TauSum, TauDepth, TauDepth2;

            internal static Moments Empty { get { return new Moments { T = 1.0 }; } }

            internal void Add(double depthM, double factor)
            {
                if (!(factor < 1.0)) return;
                double tau = factor > 1e-12 ? -Math.Log(factor) : 27.6;
                T *= factor;
                TauSum += tau;
                TauDepth += tau * depthM;
                TauDepth2 += tau * depthM * depthM;
            }

            internal double Centroid { get { return TauSum > 0.0 ? TauDepth / TauSum : 0.0; } }

            internal double Spread
            {
                get
                {
                    if (!(TauSum > 0.0)) return 0.0;
                    double m = TauDepth / TauSum, var = TauDepth2 / TauSum - m * m;
                    return var > 0.0 ? Math.Sqrt(var) : 0.0;
                }
            }
        }

        // The share of the layer's optical depth before a receiver at depth d: a uniform slab of centroid c and spread s spans c +- sqrt(3) s.
        internal static double ShareBefore(double depthM, double centroidM, double spreadM)
        {
            if (!(spreadM > 1e-9)) return depthM >= centroidM ? 1.0 : 0.0;
            return Clamp01((depthM - centroidM) / (2.0 * Math.Sqrt(3.0) * spreadM) + 0.5);
        }

        // The layer's transmittance seen by a receiver at depth d.
        internal static double TransmittanceBefore(double layerT, double depthM, double centroidM, double spreadM)
        {
            if (!(layerT < 1.0)) return 1.0;
            return Math.Pow(Math.Max(layerT, 0.0), ShareBefore(depthM, centroidM, spreadM));
        }

        private static double Clamp01(double x) { return x < 0.0 ? 0.0 : (x > 1.0 ? 1.0 : x); }
        private static double Dot(double[] a, double[] b) { return a[0] * b[0] + a[1] * b[1] + a[2] * b[2]; }
        private static double[] Cross(double[] a, double[] b) { return new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] }; }
        private static double[] Normalize(double[] a) { double n = Math.Sqrt(Dot(a, a)); return new[] { a[0] / n, a[1] / n, a[2] / n }; }
    }
}
