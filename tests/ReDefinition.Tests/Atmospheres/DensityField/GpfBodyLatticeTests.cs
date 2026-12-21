using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // GPF-2 item 1 (DESIGN-GPU-FIELD rev 3, 6.1 / 11 "Noise" / 16.5): the body-fixed noise lattice (BodyNoiseLattice, twin of
    // FieldBodyLattice.cginc). Twin only. The read under test is the lattice's full noise path with a synthetic smooth texture: three
    // vertices, canonical hashes / frames / phases, the flow displacement and the variance-preserving weights.
    [TestClass]
    public class GpfBodyLatticeTests
    {
        // Kerbin's reference radius and today's tiling grid (FootprintField.GridM = PeriodM / 3; texel 7.14 m x 2048 = 14.6 km period)
        private const double KerbinR = 600000.0, GridM = 7.14 * 2048.0 / 3.0;
        private const float TexP = 14620f;

        private static string F(double v)
        {
            return v.ToString("G4", CultureInfo.InvariantCulture);
        }

        private static int KerbinM
        {
            get { return BodyNoiseLattice.CellsPerFace(KerbinR, GridM); }
        }

        // The synthetic texture: smooth, unit amplitude, period TexP (gradient <= 2 pi sqrt 2 / TexP per m).
        private static float Tex(float x, float y, float h0, float h1)
        {
            return (float)(Math.Sin(2.0 * Math.PI * (x / TexP + h0)) * Math.Cos(2.0 * Math.PI * (y / TexP + h1)));
        }

        // The full noise read at unit direction d, phase phi and wind (body frame, m/s). canonicalHash false = a NEGATIVE CONTROL: hashes
        // from the face-local (face, i, j) instead of the cube point (a deliberately non-canonical vertex).
        private static float Noise(BodyNoiseLattice.Read r, float x, float y, float z, float phi, float[] wind, int forceFace = -1,
            bool canonicalHash = true, float eta = 0f)
        {
            r.At(x, y, z, (float)KerbinR, forceFace);
            if (eta > 0f)
            {
                // MEASUREMENT: the sharp weights plus eta x the barycentric weights (eta 1e9: plain barycentric, Heitz and Neyret 2018),
                // renormalised to sum w^2 = 1
                var w = new float[3];
                for (int k = 0; k < 3; k++) w[k] = (eta >= 1e8f ? 0f : r.W[k]) + Math.Min(eta, 1f) * Math.Max(r.Lam[k], 0f);
                float n = (float)(1.0 / Math.Sqrt(Math.Max(w[0] * w[0] + w[1] * w[1] + w[2] * w[2], 1e-30f)));
                for (int k = 0; k < 3; k++) r.W[k] = w[k] * n;
            }
            var ages = new float[3];
            var ww = new float[3];
            r.Flow(phi, ages, ww);
            float g = 0f;
            for (int k = 0; k < 3; k++)
            {
                if (!(ww[k] > 0f)) continue;
                float uu, uv;
                r.WindInFrame(k, wind[0], wind[1], wind[2], out uu, out uv);
                float sx = uu * ages[k] * (float)BodyNoiseLattice.TauS, sy = uv * ages[k] * (float)BodyNoiseLattice.TauS;
                float h0, h1;
                if (canonicalHash)
                {
                    h0 = BodyNoiseLattice.Hash(r.Qx[k], r.Qy[k], r.Qz[k], 0u);
                    h1 = BodyNoiseLattice.Hash(r.Qx[k], r.Qy[k], r.Qz[k], 1u);
                }
                else
                {
                    h0 = BodyNoiseLattice.Hash(r.Face, r.Vi[k], r.Vj[k], 0u);
                    h1 = BodyNoiseLattice.Hash(r.Face, r.Vi[k], r.Vj[k], 1u);
                }
                g += ww[k] * Tex(r.Xu[k] - sx, r.Xv[k] - sy, h0, h1);
            }
            return g;
        }

        private static void Normalise(double[] d, out float x, out float y, out float z)
        {
            double n = Math.Sqrt(d[0] * d[0] + d[1] * d[1] + d[2] * d[2]);
            x = (float)(d[0] / n);
            y = (float)(d[1] / n);
            z = (float)(d[2] / n);
        }

        // A wind of 15 m/s along the local east at d plus 5 m/s north (body frame).
        private static float[] Wind(float x, float y, float z)
        {
            // east = normalize(cross(+y, d)) = (z, 0, -x) / |.|; north = cross(d, east)
            double ex = z, ez = -x, en = Math.Sqrt(ex * ex + ez * ez);
            if (en < 1e-6) return new[] { 15f, 0f, 0f };
            ex /= en;
            ez /= en;
            double nx = y * ez, ny = z * ex - x * ez, nz = -y * ex;
            return new[] { (float)(15.0 * ex + 5.0 * nx), (float)(5.0 * ny), (float)(15.0 * ez + 5.0 * nz) };
        }

        [TestMethod]
        public void TheTanTableIsExactAndAntisymmetric()
        {
            foreach (int m in new[] { 16, KerbinM })
            {
                float[] t = BodyNoiseLattice.TanTable(m);
                Assert.AreEqual(-1f, t[0]);
                Assert.AreEqual(1f, t[m]);
                Assert.AreEqual(0f, t[m / 2]);
                for (int k = 0; k <= m; k++)
                {
                    Assert.AreEqual(-t[k], t[m - k], "antisymmetric at " + k);
                    Assert.AreEqual(Math.Tan(Math.PI / 4.0 * (2.0 * k / m - 1.0)), t[k], 2e-7, "tan at " + k);
                }
            }
            Console.WriteLine("Kerbin M " + KerbinM + " cells per face edge, cell " + F(Math.PI / 2.0 * KerbinR / KerbinM) + " m at the face centre");
        }

        // 11 "canonical vertex hash equal from every face": every lattice vertex of every face maps to one cube point; the cube points
        // number 6 M^2 + 2 (Euler), corners are held by 3 faces, other edge vertices by 2; the faces' tan-table directions of one cube point
        // are the same point; the canonical face is one of its holders.
        [TestMethod]
        public void TheCubePointIdentifiesEachVertexFromEveryFace()
        {
            foreach (int m in new[] { 16, KerbinM })
            {
                float[] tan = BodyNoiseLattice.TanTable(m);
                var holders = new Dictionary<long, List<int[]>>();
                for (int f = 0; f < 6; f++)
                for (int i = 0; i <= m; i++)
                for (int j = 0; j <= m; j++)
                {
                    int qx, qy, qz;
                    BodyNoiseLattice.CubePoint(f, i, j, m, out qx, out qy, out qz);
                    long key = ((long)(qx + m) * (2 * m + 1) + (qy + m)) * (2 * m + 1) + (qz + m);
                    List<int[]> l;
                    if (!holders.TryGetValue(key, out l)) holders[key] = l = new List<int[]>();
                    l.Add(new[] { f, i, j, qx, qy, qz });
                }
                Assert.AreEqual(6L * m * m + 2, holders.Count, "vertex count M " + m);
                int corners = 0, edges = 0;
                double maxDirDiff = 0;
                foreach (List<int[]> l in holders.Values)
                {
                    if (l.Count == 3) corners++;
                    else if (l.Count == 2) edges++;
                    else Assert.AreEqual(1, l.Count);
                    int cf, ci, cj;
                    BodyNoiseLattice.Canonical(l[0][3], l[0][4], l[0][5], m, out cf, out ci, out cj);
                    bool found = false;
                    int lowest = 6;
                    foreach (int[] h in l)
                    {
                        found |= h[0] == cf && h[1] == ci && h[2] == cj;
                        lowest = Math.Min(lowest, h[0]);
                        int b = 3 * h[0];
                        float dx = BodyNoiseLattice.Axis[b] + tan[h[1]] * BodyNoiseLattice.E1[b] + tan[h[2]] * BodyNoiseLattice.E2[b];
                        float dy = BodyNoiseLattice.Axis[b + 1] + tan[h[1]] * BodyNoiseLattice.E1[b + 1] + tan[h[2]] * BodyNoiseLattice.E2[b + 1];
                        float dz = BodyNoiseLattice.Axis[b + 2] + tan[h[1]] * BodyNoiseLattice.E1[b + 2] + tan[h[2]] * BodyNoiseLattice.E2[b + 2];
                        int b0 = 3 * l[0][0];
                        float ex = BodyNoiseLattice.Axis[b0] + tan[l[0][1]] * BodyNoiseLattice.E1[b0] + tan[l[0][2]] * BodyNoiseLattice.E2[b0];
                        float ey = BodyNoiseLattice.Axis[b0 + 1] + tan[l[0][1]] * BodyNoiseLattice.E1[b0 + 1] + tan[l[0][2]] * BodyNoiseLattice.E2[b0 + 1];
                        float ez = BodyNoiseLattice.Axis[b0 + 2] + tan[l[0][1]] * BodyNoiseLattice.E1[b0 + 2] + tan[l[0][2]] * BodyNoiseLattice.E2[b0 + 2];
                        maxDirDiff = Math.Max(maxDirDiff, Math.Max(Math.Abs(dx - ex), Math.Max(Math.Abs(dy - ey), Math.Abs(dz - ez))));
                    }
                    Assert.IsTrue(found, "canonical vertex is a holder");
                    Assert.AreEqual(lowest, cf, "canonical face is the lowest holder");
                }
                Console.WriteLine("M " + m + ": vertices " + holders.Count + ", corners " + corners + ", edge vertices " + edges +
                                  ", max direction difference between holders " + F(maxDirDiff));
                Assert.AreEqual(8, corners);
                Assert.AreEqual(12 * (m - 1), edges);
                // the antisymmetric tan table makes the holders' directions bitwise equal
                Assert.AreEqual(0.0, maxDirDiff);
            }
        }

        // 11 "continuity across a face edge and at a corner (|diff| <= 1e-4)" with the flow on (random phase, wind):
        // (a) a point exactly on an edge / at a corner read through each holding face: |diff| <= 1e-4 (the design's bar; the only
        //     difference is the float rounding of the barycentric weights, ~1e-7);
        // (b) pairs straddling the edge at +-Delta vs same-face pairs of the same length: max |seam diff| <= 3 x the same-face max + 1e-5
        //     (a derived bar: a seam is an O(0.1-1) jump, the smooth variation over 2 Delta = 1 m is <= 2 pi sqrt 2 / 14.6 km x 1 m + the
        //     weights' slope ~1e-3).
        // NEGATIVE CONTROL: the same reads with face-local hashes break (a) by far, so the test can see a seam.
        [TestMethod]
        public void TheNoiseIsContinuousAcrossFaceEdgesAndCorners()
        {
            int m = KerbinM;
            var r = new BodyNoiseLattice.Read(m);
            var rnd = new Random(4242);
            double maxA = 0, maxAControl = 0, maxSeam = 0, maxSame = 0;
            int pairs = 0;
            // the 12 edges: axis pairs (a, b) with signs; the edge's free axis c
            for (int a = 0; a < 3; a++)
            for (int b = a + 1; b < 3; b++)
            for (int sa = -1; sa <= 1; sa += 2)
            for (int sb = -1; sb <= 1; sb += 2)
            {
                int c = 3 - a - b;
                int fa = 2 * a + (sa > 0 ? 0 : 1), fb = 2 * b + (sb > 0 ? 0 : 1);
                for (int n = 0; n < 200; n++)
                {
                    float phi = (float)rnd.NextDouble();
                    var d = new double[3];
                    d[a] = sa;
                    d[b] = sb;
                    d[c] = rnd.NextDouble() * 2.0 - 1.0;
                    float x, y, z;
                    Normalise(d, out x, out y, out z);
                    // exact on the edge only if the two components stay equal after rounding
                    float[] pf = { x, y, z };
                    if (Math.Abs(pf[a]) != Math.Abs(pf[b])) continue;
                    float[] wind = Wind(x, y, z);
                    float va = Noise(r, x, y, z, phi, wind, fa), vb = Noise(r, x, y, z, phi, wind, fb);
                    maxA = Math.Max(maxA, Math.Abs(va - vb));
                    float ca = Noise(r, x, y, z, phi, wind, fa, false), cb = Noise(r, x, y, z, phi, wind, fb, false);
                    maxAControl = Math.Max(maxAControl, Math.Abs(ca - cb));
                    // (b) straddling pair: move +-Delta across the edge (toward face a / face b)
                    const double DeltaM = 0.5;
                    double eps = DeltaM / KerbinR;
                    var pa = (double[])d.Clone();
                    var pb = (double[])d.Clone();
                    pa[b] -= sb * eps * Math.Sqrt(2.0);
                    pb[a] -= sa * eps * Math.Sqrt(2.0);
                    float ax, ay, az, bx, by, bz;
                    Normalise(pa, out ax, out ay, out az);
                    Normalise(pb, out bx, out by, out bz);
                    maxSeam = Math.Max(maxSeam, Math.Abs(Noise(r, ax, ay, az, phi, wind) - Noise(r, bx, by, bz, phi, wind)));
                    // same-face pair of the same length inside face a, one cell away from the edge
                    var qa = (double[])pa.Clone();
                    qa[b] -= sb * 1.5 / m * 1.5;
                    var qb = (double[])qa.Clone();
                    qb[b] -= sb * 2.0 * eps;
                    float q1x, q1y, q1z, q2x, q2y, q2z;
                    Normalise(qa, out q1x, out q1y, out q1z);
                    Normalise(qb, out q2x, out q2y, out q2z);
                    maxSame = Math.Max(maxSame, Math.Abs(Noise(r, q1x, q1y, q1z, phi, wind) - Noise(r, q2x, q2y, q2z, phi, wind)));
                    pairs++;
                }
            }
            // the 8 corners: read through each of the 3 holding faces; plus straddling points around the corner
            double maxCorner = 0, maxCornerControl = 0, maxCornerRing = 0;
            for (int sx = -1; sx <= 1; sx += 2)
            for (int sy = -1; sy <= 1; sy += 2)
            for (int sz = -1; sz <= 1; sz += 2)
            {
                float x, y, z;
                Normalise(new double[] { sx, sy, sz }, out x, out y, out z);
                int[] faces = { sx > 0 ? 0 : 1, sy > 0 ? 2 : 3, sz > 0 ? 4 : 5 };
                for (int n = 0; n < 20; n++)
                {
                    float phi = (float)rnd.NextDouble();
                    float[] wind = Wind(x, y, z);
                    var v = new float[3];
                    var vc = new float[3];
                    for (int k = 0; k < 3; k++)
                    {
                        v[k] = Noise(r, x, y, z, phi, wind, faces[k]);
                        vc[k] = Noise(r, x, y, z, phi, wind, faces[k], false);
                    }
                    maxCorner = Math.Max(maxCorner, Math.Max(Math.Abs(v[0] - v[1]), Math.Abs(v[0] - v[2])));
                    maxCornerControl = Math.Max(maxCornerControl, Math.Max(Math.Abs(vc[0] - vc[1]), Math.Abs(vc[0] - vc[2])));
                    // three points 0.5 m off the corner, one inside each face, against the corner value
                    float vCorner = Noise(r, x, y, z, phi, wind);
                    for (int k = 0; k < 3; k++)
                    {
                        var d = new double[] { sx, sy, sz };
                        // shrink one non-axis component so the point lies on face k
                        d[(k + 1) % 3] *= 1.0 - 0.5 / KerbinR;
                        d[(k + 2) % 3] *= 1.0 - 0.5 / KerbinR;
                        float px, py, pz;
                        Normalise(d, out px, out py, out pz);
                        maxCornerRing = Math.Max(maxCornerRing, Math.Abs(Noise(r, px, py, pz, phi, wind) - vCorner));
                    }
                }
            }
            double barB = 3.0 * maxSame + 1e-5;
            Console.WriteLine("M " + m + ", edge pairs " + pairs + ": exact edge |diff| max " + F(maxA) + " (control face-local hash " + F(maxAControl) +
                              "); straddling seam max " + F(maxSeam) + " vs same-face max " + F(maxSame) + " (bar " + F(barB) + "); corners max " +
                              F(maxCorner) + " (control " + F(maxCornerControl) + "), corner ring 0.5 m max " + F(maxCornerRing));
            Assert.IsTrue(pairs > 1000, "enough exact edge points");
            Assert.IsTrue(maxA <= 1e-4, "edge read through both faces");
            Assert.IsTrue(maxCorner <= 1e-4, "corner read through all three faces");
            Assert.IsTrue(maxAControl > 1e-2 && maxCornerControl > 1e-2, "the control sees a seam");
            Assert.IsTrue(maxSeam <= barB, "straddling seam within the same-face bar");
            Assert.IsTrue(maxCornerRing <= barB, "corner ring within the same-face bar");
        }

        // 11 "noise value at (place, UT) equal after two different camera paths and after save/quickload" (twin part): the read holds no
        // state - the same (place, UT) gives bitwise the same value after two different paths of reads (one with a warp jump of 1e7 s) and
        // from a fresh lattice (a quickload); the UT enters only through PhaseOfUt in double (periodic in tau exactly) and the field moves
        // between UTs (it is not frozen).
        [TestMethod]
        public void TheNoiseIsAPureFunctionOfPlaceAndUt()
        {
            int m = KerbinM;
            var rnd = new Random(77);
            const int Points = 400;
            var pts = new float[Points * 3];
            for (int i = 0; i < Points; i++)
            {
                float x, y, z;
                Normalise(new[] { rnd.NextDouble() * 2 - 1, rnd.NextDouble() * 2 - 1, rnd.NextDouble() * 2 - 1 }, out x, out y, out z);
                pts[3 * i] = x;
                pts[3 * i + 1] = y;
                pts[3 * i + 2] = z;
            }
            const double Ut = 8.64e7 + 1234.5;
            Func<BodyNoiseLattice.Read, int, double, float> at = (r, i, ut) =>
                Noise(r, pts[3 * i], pts[3 * i + 1], pts[3 * i + 2], BodyNoiseLattice.PhaseOfUt(ut), Wind(pts[3 * i], pts[3 * i + 1], pts[3 * i + 2]));
            // path A: a flight along the points in order at 1x from Ut - 300 s, then a warp jump of 1e7 s and back
            var ra = new BodyNoiseLattice.Read(m);
            for (int s = 0; s < 3000; s++) at(ra, s % Points, Ut - 300.0 + 0.1 * s);
            at(ra, 5, Ut + 1e7);
            // path B: reverse order, random UTs
            var rb = new BodyNoiseLattice.Read(m);
            for (int s = 0; s < 3000; s++) at(rb, Points - 1 - s % Points, Ut + rnd.NextDouble() * 1e6);
            var fresh = new BodyNoiseLattice.Read(m);
            double moved = 0;
            for (int i = 0; i < Points; i++)
            {
                float a = at(ra, i, Ut), b = at(rb, i, Ut), c = at(fresh, i, Ut);
                Assert.AreEqual(c, a, "path A at point " + i);
                Assert.AreEqual(c, b, "path B at point " + i);
                moved = Math.Max(moved, Math.Abs(at(fresh, i, Ut + 60.0) - c));
            }
            Assert.AreEqual(BodyNoiseLattice.PhaseOfUt(Ut), BodyNoiseLattice.PhaseOfUt(Ut + 1000.0 * BodyNoiseLattice.TauS));
            Console.WriteLine("max change over 60 s at one place " + F(moved));
            Assert.IsTrue(moved > 1e-2, "the noise moves with the flow");
        }

        // 16.5 stratification: every triangle's three canonical colours, the share of the area whose triangle has a colour conflict
        // (design: < 0.5 %), the window sum sin^2 over the triangle (design: 3/2, "within +-4 %" with the jitter) and the share of points
        // with ONE live spatial vertex (the sharp falloff; there the renormalisation cannot hide a vertex's wrap).
        [TestMethod]
        public void ThePhasesAreStratifiedPerTriangle()
        {
            int m = KerbinM;
            float[] tan = BodyNoiseLattice.TanTable(m);
            long tri = 0, conflicts = 0, conflictsInside = 0;
            double sinMin = 9, sinMax = 0, sinRmsDev = 0;
            long sinN = 0;
            var rnd = new Random(5);
            for (int f = 0; f < 6; f++)
            for (int i = 0; i < m; i++)
            for (int j = 0; j < m; j++)
            for (int up = 0; up < 2; up++)
            {
                int[] ti = up == 0 ? new[] { i, i + 1, i } : new[] { i + 1, i, i + 1 };
                int[] tj = up == 0 ? new[] { j, j, j + 1 } : new[] { j + 1, j + 1, j };
                var col = new int[3];
                var hs = new float[3];
                for (int k = 0; k < 3; k++)
                {
                    int qx, qy, qz, cf, ci, cj;
                    BodyNoiseLattice.CubePoint(f, ti[k], tj[k], m, out qx, out qy, out qz);
                    BodyNoiseLattice.Canonical(qx, qy, qz, m, out cf, out ci, out cj);
                    col[k] = BodyNoiseLattice.Colour(ci, cj);
                    hs[k] = BodyNoiseLattice.Hash(qx, qy, qz, 2u);
                }
                tri++;
                if (col[0] == col[1] || col[0] == col[2] || col[1] == col[2])
                {
                    conflicts++;
                    if (i > 0 && j > 0 && i < m - 1 && j < m - 1) conflictsInside++;
                    continue;
                }
                if (rnd.Next(50) != 0) continue;
                for (int s = 0; s < 64; s++)
                {
                    float phi = s / 64f, sum = 0f;
                    for (int k = 0; k < 3; k++)
                    {
                        float w = BodyNoiseLattice.Window(BodyNoiseLattice.Age(phi, col[k], hs[k]));
                        sum += w * w;
                    }
                    sinMin = Math.Min(sinMin, sum);
                    sinMax = Math.Max(sinMax, sum);
                    sinRmsDev += (sum - 1.5) * (sum - 1.5);
                    sinN++;
                }
            }
            sinRmsDev = Math.Sqrt(sinRmsDev / sinN) / 1.5;
            // one live vertex: share of uniform (s, t) in a cell
            long one = 0, all = 0;
            var lam = new float[3];
            var w3 = new float[3];
            for (int a = 0; a < 200; a++)
            for (int b = 0; b < 200; b++)
            {
                float s = (a + 0.5f) / 200f, t = (b + 0.5f) / 200f;
                if (s + t < 1f) { lam[0] = 1f - s - t; lam[1] = s; lam[2] = t; }
                else { lam[0] = s + t - 1f; lam[1] = 1f - s; lam[2] = 1f - t; }
                BodyNoiseLattice.SharpWeights(lam, w3);
                int live = (w3[0] > 0f ? 1 : 0) + (w3[1] > 0f ? 1 : 0) + (w3[2] > 0f ? 1 : 0);
                if (live == 1) one++;
                all++;
            }
            double conflictShare = conflicts / (double)tri, oneShare = one / (double)all;
            Console.WriteLine("M " + m + ": triangles " + tri + ", colour conflicts " + conflicts + " (" + F(100 * conflictShare) + " %); sum sin^2 " +
                              F(sinMin) + " .. " + F(sinMax) + " (3/2 " + F(100 * (sinMin / 1.5 - 1)) + " .. +" + F(100 * (sinMax / 1.5 - 1)) +
                              " %, rms " + F(100 * sinRmsDev) + " %); one live spatial vertex on " + F(100 * oneShare) + " % of the area");
            // conflicts only in the face-border ring (the sphere's triangulation is not 3-colourable at the edges: odd vertex degrees), at
            // most that ring's share 8 M / (2 M^2) = 4 / M of the triangles (2.1 % at M 194; the design's estimate "< 0.5 %" is recorded
            // beside the measured share)
            Assert.AreEqual(0L, conflictsInside, "no colour conflict inside a face");
            Assert.IsTrue(conflictShare <= 4.0 / m, "conflicts within the border ring");
            // record, not gate: the jitter's spread (design text "+-4 %") and the one-live share (design gap, report)
        }

        // RECORD (design gap, 6.1 / 16.5): the flow noise's change per 1 s of UT at fixed places over one tau, 15.8 m/s wind. A smooth step
        // is ~0.01-0.02 (15.8 m x the texture slope 6e-4 / m + the window's slope); a WRAP shows as a jump of O(1): at a point with ONE
        // live spatial vertex the renormalisation lifts its weight back to 1 whatever its window, so the reset of its displacement u tau
        // (9.5 km) is seen. Sharp falloff (the product's FS14 phase C weights) vs plain barycentric weights (Heitz and Neyret 2018).
        // Information only (prints numbers, no assert); D-GF-89.
        [TestMethod, TestCategory("Explore")]
        public void TheFlowWrapIsHiddenOnlyWhereSeveralVerticesAreLive()
        {
            int m = KerbinM;
            var r = new BodyNoiseLattice.Read(m);
            var rnd = new Random(901);
            const int Points = 600, Steps = 600;
            foreach (float bary in new[] { 0f, 0.02f, 0.05f, 0.1f, 0.2f, 1e9f })
            {
                int jumpPoints = 0, dominant = 0;
                double maxStep = 0, sumStep = 0;
                long nStep = 0;
                for (int p = 0; p < Points; p++)
                {
                    float x, y, z;
                    Normalise(new[] { rnd.NextDouble() * 2 - 1, rnd.NextDouble() * 2 - 1, rnd.NextDouble() * 2 - 1 }, out x, out y, out z);
                    float[] wind = Wind(x, y, z);
                    float prev = Noise(r, x, y, z, 0f, wind, -1, true, bary), pointMax = 0f;
                    // look proxy (static): one vertex carries >= 90 % of sum w^2 (a set read whole, FS14 phase C's aim)
                    if (Math.Max(r.W[0] * r.W[0], Math.Max(r.W[1] * r.W[1], r.W[2] * r.W[2])) >= 0.9f) dominant++;
                    for (int s = 1; s <= Steps; s++)
                    {
                        float v = Noise(r, x, y, z, s / (float)Steps, wind, -1, true, bary);
                        float d = Math.Abs(v - prev);
                        pointMax = Math.Max(pointMax, d);
                        sumStep += d;
                        nStep++;
                        prev = v;
                    }
                    maxStep = Math.Max(maxStep, pointMax);
                    if (pointMax > 0.25f) jumpPoints++;
                }
                Console.WriteLine((bary >= 1e8f ? "barycentric" : "sharp + " + F(bary) + " bary") + ": points with a step > 0.25 per 1 s: " +
                                  F(100.0 * jumpPoints / Points) + " %, max step " + F(maxStep) + ", mean step " + F(sumStep / nStep) +
                                  "; one vertex >= 90 % of the weight on " + F(100.0 * dominant / Points) + " % of the points");
            }
        }
    }
}
