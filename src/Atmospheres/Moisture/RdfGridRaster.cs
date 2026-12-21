using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ReDefinition.Atmospheres.Advection;
using ReDefinition.Atmospheres.Skeleton;

namespace ReDefinition.Atmospheres.Moisture
{
    // ONE SKELETON RASTER OF THE GRIDDED RDF (RdfGrid's layout; the CPU twin of ReDefinitionAtmospheresRdfGrid.compute RdfGridRaster). Built in
    // double from the skeleton (Skeleton.Sample of the snapshot WITHOUT its tropical cyclones), stored as IEEE halves with RdfGrid's scales:
    // per level and texel (wind along E1, wind along E2, w, |zeta|); wind and |zeta| at the texel centre, w the plain mean of the
    // SubPoints^2 equal-angle sub-points of the texel (the centre is the middle sub-point; the solid-angle spread inside one texel is < 0.1 %
    // at n >= 64, DENSITY-RDF-REPORT 1). The TC records of the snapshot ride along: in double (the double field's analytic TC term) and as
    // the packed float records (RdfPack's TC block; the GPU and the float twin read them). Immutable after Build; a pure function of the
    // snapshot (thread-safe reads).
    internal sealed class RdfGridRaster
    {
        // the TC block of one raster on the GPU (float4): a header (x = count) and RdfPackLayout.TcCap records of TcStride float4
        internal const int TcFloat4 = 1 + RdfPackLayout.TcCap * RdfPackLayout.TcStride;

        internal readonly long Index;
        internal readonly ushort[] Halves;
        internal readonly TropicalCycloneState[] Tcs;
        internal readonly float[] TcPack;
        // a snapshot with more TCs than the cap (never silently truncated in a verdict run)
        internal readonly bool Overflow;

        private RdfGridRaster(long index, ushort[] halves, TropicalCycloneState[] tcs, float[] tcPack, bool overflow)
        {
            Index = index;
            Halves = halves;
            Tcs = tcs;
            TcPack = tcPack;
            Overflow = overflow;
        }

        internal static int Base(int level, int face, int row, int col)
        {
            return (((level * 6 + face) * RdfGrid.RasterM + row + 1) * RdfGrid.RasterM + col + 1) * 4;
        }

        // ---- half decode through a table (no allocation in the trace)
        private static readonly float[] HalfTable = BuildHalfTable();

        private static float[] BuildHalfTable()
        {
            var t = new float[65536];
            for (int i = 0; i < t.Length; i++) t[i] = RdfGrid.FromHalf((ushort)i);
            return t;
        }

        internal static float Half(ushort h) { return HalfTable[h]; }

        // the decoded components at a half offset b (Base(...)): wind E1, wind E2 (body m/s), w (body m/s), |zeta| (body 1/s)
        internal float E1(int b) { return HalfTable[Halves[b]] * RdfGrid.InvScaleWind; }
        internal float E2(int b) { return HalfTable[Halves[b + 1]] * RdfGrid.InvScaleWind; }
        internal float W(int b) { return HalfTable[Halves[b + 2]] * RdfGrid.InvScaleW; }
        internal float Zeta(int b) { return HalfTable[Halves[b + 3]] * RdfGrid.InvScaleZeta; }

        // THE TC BLOCK of a packed slot (RdfPack.PackSnapshot's layout) as TcFloat4 float4: header (count, 0, 0, 0) then the records
        internal static float[] TcBlock(float[] packed, int o)
        {
            var t = new float[TcFloat4 * 4];
            t[0] = packed[o + 3];
            Array.Copy(packed, o + RdfPackLayout.TcBase * 4, t, 4, RdfPackLayout.TcCap * RdfPackLayout.TcStride * 4);
            return t;
        }

        // THE GPU RASTER PACK (in place): the slot the raster kernel evaluates holds no TC (count 0; the TC term is analytic)
        internal static void StripTcs(float[] packed, int o)
        {
            packed[o + 3] = 0f;
        }

        internal static SkeletonSnapshot WithoutTcs(SkeletonSnapshot s)
        {
            var c = new SkeletonSnapshot { Ut = s.Ut, DeclinationLag = s.DeclinationLag, Templates = s.Templates, WComp = s.WComp, WCompClamped = s.WCompClamped, SubR = s.SubR, MaskK = s.MaskK };
            foreach (SkeletonSystem y in s.Systems)
                if (y.Kind != SystemKind.TropicalCyclone) c.Systems.Add(y);
            return c;
        }

        // the sub-point offsets inside a texel (equal-angle; the middle one is the centre)
        internal static double SubOffset(int a) { return (a + 0.5) / RdfGrid.SubPoints - 0.5; }

        // BUILDS the raster of the snapshot at raster index (UT = index x 600) in double; parallel over face rows (pure: every texel is a
        // function of the snapshot only)
        internal static RdfGridRaster Build(Skeleton.Skeleton sk, long index)
        {
            return Build(sk, sk.At(index * sk.Body.Lattice.KeyframeSeconds), index);
        }

        internal static RdfGridRaster Build(Skeleton.Skeleton sk, SkeletonSnapshot snap, long index)
        {
            if (snap.Ut != index * sk.Body.Lattice.KeyframeSeconds) throw new ArgumentException("snapshot UT " + snap.Ut + " is not raster " + index, "snap");
            var packed = new float[RdfPackLayout.SlotFloats];
            bool ok = RdfPack.PackSnapshot(sk.Body, snap, packed, 0);
            var tcs = new List<TropicalCycloneState>();
            foreach (SkeletonSystem y in snap.Systems)
                if (y.Kind == SystemKind.TropicalCyclone) tcs.Add(y.Tc);
            SkeletonSnapshot use = WithoutTcs(snap);
            var h = new ushort[RdfGrid.RasterHalves];
            const int n = RdfGrid.RasterN, mm = RdfGrid.RasterM, k = RdfGrid.SubPoints;
            double st = sk.Body.St;
            Parallel.For(0, 6 * mm, () => new SkeletonSample(), (fr, ls, o) =>
            {
                int face = fr / mm, row = fr % mm - 1;
                var sum = new double[3];
                var e1 = new double[3];
                var e2 = new double[3];
                for (int col = -1; col <= n; col++)
                {
                    Array.Clear(sum, 0, 3);
                    double zeta = 0.0;
                    for (int a = 0; a < k; a++)
                    for (int b = 0; b < k; b++)
                    {
                        Vec3d p = RdfGrid.CubeDir(face, n, col + SubOffset(a), row + SubOffset(b));
                        double lat, lon;
                        RdfGrid.LatLonOf(p, out lat, out lon);
                        sk.Sample(use, lat, lon, o);
                        bool centre = a == k / 2 && b == k / 2;
                        for (int m = 0; m < 3; m++)
                        {
                            double we, wn, w;
                            SkeletonRdfField.LevelValues(o, m, out we, out wn, out w);
                            sum[m] += w;
                            if (!centre) continue;
                            Vec3d v = Sphere.Tangent(p, we, wn);
                            e1[m] = Vec3d.Dot(v, RdfGrid.FE1[face]);
                            e2[m] = Vec3d.Dot(v, RdfGrid.FE2[face]);
                        }
                        if (centre) zeta = (Math.Abs(o.ZetaGeoE) + Math.Abs(o.ZetaTcE)) * st;
                    }
                    for (int m = 0; m < 3; m++)
                    {
                        int bb = Base(m, face, row, col);
                        h[bb] = RdfGrid.ToHalf((float)e1[m] * RdfGrid.ScaleWind);
                        h[bb + 1] = RdfGrid.ToHalf((float)e2[m] * RdfGrid.ScaleWind);
                        h[bb + 2] = RdfGrid.ToHalf((float)(sum[m] / (k * k)) * RdfGrid.ScaleW);
                        h[bb + 3] = RdfGrid.ToHalf((float)zeta * RdfGrid.ScaleZeta);
                    }
                }
                return o;
            }, o => { });
            return new RdfGridRaster(index, h, tcs.ToArray(), TcBlock(packed, 0), !ok);
        }

        // a raster from halves read back from the GPU (the twins then read exactly what the kernel read); TCs from the snapshot
        internal static RdfGridRaster FromHalves(Skeleton.Skeleton sk, long index, ushort[] halves)
        {
            if (halves.Length != RdfGrid.RasterHalves) throw new ArgumentException("halves");
            SkeletonSnapshot snap = sk.At(index * sk.Body.Lattice.KeyframeSeconds);
            var packed = new float[RdfPackLayout.SlotFloats];
            bool ok = RdfPack.PackSnapshot(sk.Body, snap, packed, 0);
            var tcs = new List<TropicalCycloneState>();
            foreach (SkeletonSystem y in snap.Systems)
                if (y.Kind == SystemKind.TropicalCyclone) tcs.Add(y.Tc);
            return new RdfGridRaster(index, halves, tcs.ToArray(), TcBlock(packed, 0), !ok);
        }

        // ---- reads (manual bilinear on the face of p; the double reference and the float twin)

        // double: the 3-D tangent wind at p, w, |zeta| of level m
        internal void Sample(Vec3d p, int m, out Vec3d wind, out double w, out double zeta)
        {
            int face;
            double gx, gy, pa;
            RdfGrid.CubeLocate(p, RdfGrid.RasterN, out face, out gx, out gy, out pa);
            int i0, j0;
            double fx, fy;
            RdfGrid.Corners(RdfGrid.RasterN, gx, gy, out i0, out j0, out fx, out fy);
            int b00 = Base(m, face, j0, i0), b10 = b00 + 4, b01 = b00 + 4 * RdfGrid.RasterM, b11 = b01 + 4;
            double w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
            double c1 = w00 * E1(b00) + w10 * E1(b10) + w01 * E1(b01) + w11 * E1(b11);
            double c2 = w00 * E2(b00) + w10 * E2(b10) + w01 * E2(b01) + w11 * E2(b11);
            w = w00 * W(b00) + w10 * W(b10) + w01 * W(b01) + w11 * W(b11);
            zeta = w00 * Zeta(b00) + w10 * Zeta(b10) + w01 * Zeta(b01) + w11 * Zeta(b11);
            // the normal component that makes the face-plane vector tangent at p
            double c3 = -(c1 * Vec3d.Dot(p, RdfGrid.FE1[face]) + c2 * Vec3d.Dot(p, RdfGrid.FE2[face])) / pa;
            wind = RdfGrid.FE1[face] * c1 + RdfGrid.FE2[face] * c2 + RdfGrid.FA[face] * c3;
        }

        // float: the HLSL's GrRead (wind as a 3-D vector in wx, wy, wz)
        internal void SampleF(float px, float py, float pz, int m, out float wx, out float wy, out float wz, out float w, out float zeta)
        {
            int face;
            float gx, gy, pa;
            RdfGrid.CubeLocateF(px, py, pz, RdfGrid.RasterN, out face, out gx, out gy, out pa);
            int i0, j0;
            float fx, fy;
            RdfGrid.CornersF(RdfGrid.RasterN, gx, gy, out i0, out j0, out fx, out fy);
            int b00 = Base(m, face, j0, i0), b10 = b00 + 4, b01 = b00 + 4 * RdfGrid.RasterM, b11 = b01 + 4;
            float w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
            float c1 = w00 * E1(b00) + w10 * E1(b10) + w01 * E1(b01) + w11 * E1(b11);
            float c2 = w00 * E2(b00) + w10 * E2(b10) + w01 * E2(b01) + w11 * E2(b11);
            w = w00 * W(b00) + w10 * W(b10) + w01 * W(b01) + w11 * W(b11);
            zeta = w00 * Zeta(b00) + w10 * Zeta(b10) + w01 * Zeta(b01) + w11 * Zeta(b11);
            int f3 = 3 * face;
            float d1 = px * RdfGrid.FE1f[f3] + py * RdfGrid.FE1f[f3 + 1] + pz * RdfGrid.FE1f[f3 + 2];
            float d2 = px * RdfGrid.FE2f[f3] + py * RdfGrid.FE2f[f3 + 1] + pz * RdfGrid.FE2f[f3 + 2];
            float c3 = -(c1 * d1 + c2 * d2) / pa;
            wx = RdfGrid.FE1f[f3] * c1 + RdfGrid.FE2f[f3] * c2 + RdfGrid.FAf[f3] * c3;
            wy = RdfGrid.FE1f[f3 + 1] * c1 + RdfGrid.FE2f[f3 + 1] * c2 + RdfGrid.FAf[f3 + 1] * c3;
            wz = RdfGrid.FE1f[f3 + 2] * c1 + RdfGrid.FE2f[f3 + 2] * c2 + RdfGrid.FAf[f3 + 2] * c3;
        }
    }
}
