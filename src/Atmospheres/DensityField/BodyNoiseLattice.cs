using System;

namespace ReDefinition.Atmospheres.DensityField
{
    // GPF-2 item 1 (DESIGN-GPU-FIELD rev 3, 6.1 / 16.5; D2, D16): THE BODY-FIXED NOISE LATTICE. CPU twin of FieldBodyLattice.cginc (same
    // operation order, single precision); engine-free.
    //
    // LATTICE: the equal-angle cubed sphere of L0Cube (same face frames: faces 0..5 = +x, -x, +y, -y, +z, -z, y = the spin axis), M cells
    // per face edge (CellsPerFace: today's tiling grid FootprintField.GridM rounded to whole cells per face). Each square is split on its
    // ANTI-diagonal (16.5): lower triangle (i, j), (i + 1, j), (i, j + 1) where s + t < 1, upper (i + 1, j + 1), (i, j + 1), (i + 1, j)
    // otherwise, barycentric weights in the face's equal-angle (s, t). Along a face edge the edge is a side of the adjoining triangle on
    // both faces and the equal-angle coordinate along it is the same on both faces (up to orientation), so the weights agree there: the
    // blend is continuous across edges and corners (corner valence 3).
    //
    // CANONICAL VERTEX (D16): a vertex is identified by its integer CUBE POINT Q = M n + (2i - M) e1 + (2j - M) e2 (components in [-M, M]),
    // the same integers from every face that holds it. Its canonical face is the lowest face index holding Q (|Q_axis| = M, order x, y,
    // z), its coordinates there (ci, cj); hash offsets and phase come from Q, the colour from (ci, cj), the tangent frame from Q through
    // the tan table (Frame), so a vertex reads the same from every face (bitwise).
    //
    // TANGENT FRAME: n = normalize(T[(Q + M) / 2]) per component (T the tan table; = axis + T[i] e1 + T[j] e2 of every holding face),
    // e1 = normalize(cross(a, n)) with a = the spin axis (+y) - the local east - or, where |dot(a, n)| > PoleDot (only interior vertices
    // of the +-y faces), their common first axis +x projected into the tangent plane; e2 = cross(n, e1). A read at body direction d (unit) takes x_v = R_ref (dot(d, e1), dot(d, e2)) (m): R_ref
    // the body's reference radius, NOT |p|, so the horizontal pattern does not scale with altitude (vertical columns).
    //
    // TAN TABLE (1.4 lever): T[k] = tan(pi / 4 (2 k / M - 1)), k = 0..M, exact +-1 at the ends and antisymmetric (T[M - k] = -T[k]),
    // shared by all six faces (their equal-angle layouts are identical). It replaces two tan per vertex on the GPU (Buffer _FbTan).
    //
    // PHASED FLOW NOISE (D2, 6.1; 16.5): vertex v has the phase origin t0_v / tau = colour / 3 + (hash - 1/2) / 12 (colour (ci - cj) mod 3
    // on the canonical face: every triangle's three phases ~1/3 apart, so sum sin^2 = 3/2 up to the jitter); its age a_v = frac(phi -
    // t0_v / tau) with phi = (UT mod tau) / tau reduced in DOUBLE on the CPU (PhaseOfUt), so the result is a pure function of (place, UT):
    // no accumulator, no camera or warp history. The read is displaced by u_v a_v tau (u_v the wind projected into the vertex frame) and
    // weighted by sin(pi a_v); the variance-preserving renormalisation follows. Method: phased regeneration of advected texture (Fabrice
    // Neyret, "Advected Textures", SCA 2003) with the variance-preserving blend of Heitz and Neyret 2018; the vertex hash is pcg3d (Mark
    // Jarzynski, Marc Olano, "Hash Functions for GPU Rendering", JCGT 9(3), 2020).
    internal static class BodyNoiseLattice
    {
        internal const int Faces = 6;
        // tau = 600 s body-equivalent (6.1, 16.5: the refined keyframe step; UT-pure, no rate dependence)
        internal const double TauS = 600.0;
        // the tangent frame's pole switch (6.1)
        internal const float PoleDot = 0.9f;
        // phase jitter amplitude in units of tau: (hash - 1/2) / 12 = +-1/24 (16.5)
        internal const float PhaseJitter = 1f / 12f;
        internal const uint Seed = 0x46424C54u;   // "FBLT"

        // The sharp spatial falloff in barycentric terms (the twin of FootprintField.VerticesSharp's radial falloff r^2 = FootFalloffR2 =
        // 0.25 on the simplex lattice, whose triangle height is sqrt(2/3) sqrt(3)/2 = 0.7071 lattice units): a vertex is live where its
        // barycentric weight exceeds 1 - 0.5 / 0.7071 = 0.2929; w = max(lambda - LambdaCut, 0)^2, then FootprintField.FootSoftE as today.
        internal const float LambdaCut = 0.29289322f;

        // face frames (x, y, z) per face; identical to L0Cube (e1 x e2 = n)
        internal static readonly float[] Axis = { 1, 0, 0, -1, 0, 0, 0, 1, 0, 0, -1, 0, 0, 0, 1, 0, 0, -1 };
        internal static readonly float[] E1 = { 0, 0, -1, 0, 0, 1, 1, 0, 0, 1, 0, 0, 1, 0, 0, -1, 0, 0 };
        internal static readonly float[] E2 = { 0, 1, 0, 0, 1, 0, 0, 0, -1, 0, 0, 1, 0, 1, 0, 0, 1, 0 };

        // Cells per face edge for a body of reference radius radiusM and the tiling grid gridM (m): the face edge's arc pi/2 R in whole
        // cells (>= 2, even so the face centre is a vertex and the tan table holds an exact 0).
        internal static int CellsPerFace(double radiusM, double gridM)
        {
            int m = (int)Math.Round(Math.PI / 2.0 * radiusM / gridM);
            m += m & 1;
            return Math.Max(m, 2);
        }

        // The tan table of M cells (M + 1 floats).
        internal static float[] TanTable(int m)
        {
            var t = new float[m + 1];
            for (int k = 0; k <= m / 2; k++)
            {
                float v = k == 0 ? -1f : (float)Math.Tan(Math.PI / 4.0 * (2.0 * k / m - 1.0));
                t[k] = v;
                t[m - k] = -v;
            }
            if ((m & 1) == 0) t[m / 2] = 0f;
            return t;
        }

        // The face of direction d: the largest |component|, ties to the lowest face index (x before y before z).
        internal static int FaceOf(float x, float y, float z)
        {
            float ax = Math.Abs(x), ay = Math.Abs(y), az = Math.Abs(z);
            if (ax >= ay && ax >= az) return x >= 0f ? 0 : 1;
            if (ay >= az) return y >= 0f ? 2 : 3;
            return z >= 0f ? 4 : 5;
        }

        // One equal-angle axis of a face: the cell index k and the fraction s from the tangent-plane components p (along the axis) and dn
        // (along the face normal), measured FROM THE NEARER FACE EDGE: 1 + u = 4/pi atan((dn + p) / (dn - p)) for p < 0 and 1 - u = 4/pi
        // atan((dn - p) / (dn + p)) for p >= 0 (atan(1) -/+ atan(a) identities). Near an edge the distance to it keeps full float precision
        // (no cell coordinate ~M is formed: at M = 194 that would cost 1.5e-5 cells, a 3e-4 seam), and the two faces of an edge evaluate the
        // same expression on the same floats (their along-edge axes agree up to sign), so a point on the edge gets the same weights from both.
        internal static void Axis1(float p, float dn, int m, out int k, out float s)
        {
            const float TwoOverPi = 0.636619772f;
            if (p < 0f)
            {
                float e = (float)Math.Atan((dn + p) / (dn - p)) * TwoOverPi * m;   // cells from the - edge = (1 + u) M / 2
                float fl = (float)Math.Floor(e);
                k = (int)fl;
                s = e - fl;
                if (k > m - 1) { k = m - 1; s = 1f; }
                if (k < 0) { k = 0; s = e; }
            }
            else
            {
                float e = (float)Math.Atan((dn - p) / (dn + p)) * TwoOverPi * m;   // cells from the + edge = (1 - u) M / 2
                float fl = (float)Math.Floor(e);
                k = m - 1 - (int)fl;
                s = 1f - (e - fl);
                if (k < 0) { k = 0; s = 0f; }
                if (k > m - 1) { k = m - 1; s = 1f - e; }
            }
        }

        // The triangle of d on face f (f < 0: FaceOf(d)): the three vertices' face coordinates (vi, vj) and barycentric weights lam.
        internal static int Locate(float x, float y, float z, int m, int f, int[] vi, int[] vj, float[] lam)
        {
            if (f < 0) f = FaceOf(x, y, z);
            int b = 3 * f;
            float dn = x * Axis[b] + y * Axis[b + 1] + z * Axis[b + 2];
            int i, j;
            float s, t;
            Axis1(x * E1[b] + y * E1[b + 1] + z * E1[b + 2], dn, m, out i, out s);
            Axis1(x * E2[b] + y * E2[b + 1] + z * E2[b + 2], dn, m, out j, out t);
            if (s + t < 1f)
            {
                vi[0] = i; vj[0] = j; lam[0] = 1f - s - t;
                vi[1] = i + 1; vj[1] = j; lam[1] = s;
                vi[2] = i; vj[2] = j + 1; lam[2] = t;
            }
            else
            {
                vi[0] = i + 1; vj[0] = j + 1; lam[0] = s + t - 1f;
                vi[1] = i; vj[1] = j + 1; lam[1] = 1f - s;
                vi[2] = i + 1; vj[2] = j; lam[2] = 1f - t;
            }
            return f;
        }

        // The integer cube point of vertex (i, j) of face f.
        internal static void CubePoint(int f, int i, int j, int m, out int qx, out int qy, out int qz)
        {
            int b = 3 * f, a = 2 * i - m, c = 2 * j - m;
            qx = m * (int)Axis[b] + a * (int)E1[b] + c * (int)E2[b];
            qy = m * (int)Axis[b + 1] + a * (int)E1[b + 1] + c * (int)E2[b + 1];
            qz = m * (int)Axis[b + 2] + a * (int)E1[b + 2] + c * (int)E2[b + 2];
        }

        // The canonical face (lowest index holding Q) and the vertex's coordinates there.
        internal static void Canonical(int qx, int qy, int qz, int m, out int cf, out int ci, out int cj)
        {
            if (qx == m) cf = 0;
            else if (qx == -m) cf = 1;
            else if (qy == m) cf = 2;
            else if (qy == -m) cf = 3;
            else if (qz == m) cf = 4;
            else cf = 5;
            int b = 3 * cf;
            ci = (qx * (int)E1[b] + qy * (int)E1[b + 1] + qz * (int)E1[b + 2] + m) / 2;
            cj = (qx * (int)E2[b] + qy * (int)E2[b + 1] + qz * (int)E2[b + 2] + m) / 2;
        }

        // The vertex hash: PCG3D (Jarzynski and Olano 2020, "Hash Functions for GPU Rendering", JCGT 9 (3), the pcg3d function) of the
        // cube point (canonical by construction), the seed on x; three 32-bit outputs at once, ~half the ALU of four LowBias32 rounds (1.4).
        internal static void Pcg3(int qx, int qy, int qz, out uint hx, out uint hy, out uint hz)
        {
            unchecked
            {
                uint x = ((uint)qx ^ Seed) * 1664525u + 1013904223u, y = (uint)qy * 1664525u + 1013904223u, z = (uint)qz * 1664525u + 1013904223u;
                x += y * z; y += z * x; z += x * y;
                x ^= x >> 16; y ^= y >> 16; z ^= z >> 16;
                x += y * z; y += z * x; z += x * y;
                hx = x; hy = y; hz = z;
            }
        }

        // Stream k of the vertex hash in [0, 1) (24 bits): 0 / 1 the texture offset, 2 the phase jitter.
        internal static float Hash(int qx, int qy, int qz, uint k)
        {
            uint hx, hy, hz;
            Pcg3(qx, qy, qz, out hx, out hy, out hz);
            uint h = k == 0u ? hx : (k == 1u ? hy : hz);
            return (h >> 8) * (1f / 16777216f);
        }

        // The 3-colouring of the anti-diagonal split on the canonical face.
        internal static int Colour(int ci, int cj)
        {
            return ((ci - cj) % 3 + 3) % 3;
        }

        // The vertex's tangent frame (n, e1, e2; 9 floats into o at k) straight from its cube point: the unnormalised direction is
        // (T[(qx + M) / 2], T[(qy + M) / 2], T[(qz + M) / 2]) - the axis component reads T[M] = 1 or T[0] = -1, the tangential ones
        // tan(pi / 4 q_c / M) - the same as axis + T[i] e1 + T[j] e2 of every holding face, bitwise (antisymmetric table), with no face
        // frame and no canonical face.
        internal static void Frame(int qx, int qy, int qz, int m, float[] tan, float[] o, int k)
        {
            float nx = tan[(qx + m) / 2], ny = tan[(qy + m) / 2], nz = tan[(qz + m) / 2];
            float rn = 1f / (float)Math.Sqrt(nx * nx + ny * ny + nz * nz);
            nx *= rn; ny *= rn; nz *= rn;
            float ex, ey, ez;
            if (Math.Abs(ny) > PoleDot)
            {
                // the +-y faces' first axis (+x on both) in the tangent plane (only +-y face interiors)
                ex = 1f - nx * nx; ey = -nx * ny; ez = -nx * nz;
            }
            else
            {
                // cross((0, 1, 0), n) = (nz, 0, -nx): the local east
                ex = nz; ey = 0f; ez = -nx;
            }
            float re = 1f / (float)Math.Sqrt(ex * ex + ey * ey + ez * ez);
            ex *= re; ey *= re; ez *= re;
            o[k] = nx; o[k + 1] = ny; o[k + 2] = nz;
            o[k + 3] = ex; o[k + 4] = ey; o[k + 5] = ez;
            // e2 = cross(n, e1)
            o[k + 6] = ny * ez - nz * ey;
            o[k + 7] = nz * ex - nx * ez;
            o[k + 8] = nx * ey - ny * ex;
        }

        // (UT mod tau) / tau in double: the one UT-dependent float the GPU gets (pure in UT).
        internal static float PhaseOfUt(double ut, double tau = TauS)
        {
            double r = ut - tau * Math.Floor(ut / tau);
            float p = (float)(r / tau);
            return p >= 1f ? 0f : p;
        }

        // The vertex's age in [0, 1) (units of tau) at the phase phi.
        internal static float Age(float phi, int colour, float hash)
        {
            float t0 = colour * (1f / 3f) + (hash - 0.5f) * PhaseJitter;
            float a = phi - t0;
            return a - (float)Math.Floor(a);
        }

        internal static float Window(float age)
        {
            return (float)Math.Sin(Math.PI * age);
        }

        // The spatial weights of the three vertices from the barycentric weights (the sharp falloff with the soft threshold, normalised
        // to sum w^2 = 1; twin FbSharpWeights).
        internal static void SharpWeights(float[] lam, float[] w)
        {
            for (int k = 0; k < 3; k++)
            {
                float a = Math.Max(lam[k] - LambdaCut, 0f);
                w[k] = a * a;
            }
            float n = (float)(1.0 / Math.Sqrt(Math.Max(w[0] * w[0] + w[1] * w[1] + w[2] * w[2], 1e-30f)));
            for (int k = 0; k < 3; k++) w[k] = FieldType.Clamp01((w[k] * n - FootprintField.FootSoftE) / (1f - FootprintField.FootSoftE));
            n = (float)(1.0 / Math.Sqrt(Math.Max(w[0] * w[0] + w[1] * w[1] + w[2] * w[2], 1e-30f)));
            for (int k = 0; k < 3; k++) w[k] *= n;
        }

        // One located read: the three vertices' frames, hashes, colours and spatial weights at body direction d (unit).
        internal sealed class Read
        {
            internal readonly int M;
            internal readonly float[] Tan;
            internal readonly int[] Vi = new int[3], Vj = new int[3], Qx = new int[3], Qy = new int[3], Qz = new int[3], Colours = new int[3];
            internal readonly float[] Lam = new float[3], W = new float[3], Frames = new float[27], Xu = new float[3], Xv = new float[3];
            internal int Face;

            internal Read(int m)
            {
                M = m;
                Tan = TanTable(m);
            }

            // Locate d (unit; forceFace < 0: its own face) and fill every per-vertex quantity; rRef the reference radius (m).
            internal void At(float x, float y, float z, float rRef, int forceFace = -1)
            {
                Face = Locate(x, y, z, M, forceFace, Vi, Vj, Lam);
                SharpWeights(Lam, W);
                for (int k = 0; k < 3; k++)
                {
                    CubePoint(Face, Vi[k], Vj[k], M, out Qx[k], out Qy[k], out Qz[k]);
                    int cf, ci, cj;
                    Canonical(Qx[k], Qy[k], Qz[k], M, out cf, out ci, out cj);
                    Colours[k] = Colour(ci, cj);
                    Frame(Qx[k], Qy[k], Qz[k], M, Tan, Frames, 9 * k);
                    int b = 9 * k;
                    Xu[k] = rRef * (x * Frames[b + 3] + y * Frames[b + 4] + z * Frames[b + 5]);
                    Xv[k] = rRef * (x * Frames[b + 6] + y * Frames[b + 7] + z * Frames[b + 8]);
                }
            }

            // The flow weights at phase phi: ages (units of tau) and ww = W sin(pi age), renormalised to sum ww^2 = 1 (floor 1e-30; twin
            // FbFlowWeights). Hash streams: 0 / 1 the texture offset, 2 the phase jitter.
            internal void Flow(float phi, float[] ages, float[] ww)
            {
                float s2 = 0f;
                for (int k = 0; k < 3; k++)
                {
                    ages[k] = Age(phi, Colours[k], Hash(Qx[k], Qy[k], Qz[k], 2u));
                    ww[k] = W[k] * Window(ages[k]);
                    s2 += ww[k] * ww[k];
                }
                float n = (float)(1.0 / Math.Sqrt(Math.Max(s2, 1e-30f)));
                for (int k = 0; k < 3; k++) ww[k] *= n;
            }

            // The wind vector (body frame, m/s) projected into vertex k's frame.
            internal void WindInFrame(int k, float wx, float wy, float wz, out float uu, out float uv)
            {
                int b = 9 * k;
                uu = wx * Frames[b + 3] + wy * Frames[b + 4] + wz * Frames[b + 5];
                uv = wx * Frames[b + 6] + wy * Frames[b + 7] + wz * Frames[b + 8];
            }
        }
    }
}
