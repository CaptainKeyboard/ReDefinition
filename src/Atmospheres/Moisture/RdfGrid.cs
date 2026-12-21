using System;
using ReDefinition.Atmospheres.Advection;
using ReDefinition.Atmospheres.BodyParameters;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE GRIDDED-SKELETON RDF: LAYOUT AND GEOMETRY (D-RDF-1, D-RDF-3; engine-free). The RDF back trajectories trace through skeleton RASTERS
    // (wind, w, |zeta| per moisture level, written per snapshot; LAGRANTO / MPTRAC practice) instead of evaluating the analytic skeleton per
    // stage, which measured ~1 000x over budget (D-RDF-1).
    // RASTERS (D-RDF-3 a): equal-angle cubed sphere, the faces of grid L0 (L0Cube; here in the P16 frame, z north: L0Cube's (x, y, z) ->
    //   (x, z, y)), RasterN^2 texels per face plus ONE ghost ring evaluated directly beyond every face edge (the bilinear read never leaves
    //   its face); per level four IEEE halves: wind along the face's E1 / E2 axes (body m/s, x ScaleWind), w (body m/s, x ScaleW = mm/s) as
    //   the AREA MEAN over the texel footprint (SubPoints^2 equal-angle sub-points; GRID-RDF-CHECK C2, DENSITY-RDF-REPORT 2.6: point samples
    //   alias narrow w bands), |zeta| (body 1/s, x ScaleZeta) at the texel centre. Without the tropical cyclones: their wind, w (with the
    //   Ekman share) and vorticity are an ANALYTIC TC TERM per stage from the raster snapshot's TC records (GRID-RDF-REPORT 2.5).
    // TIME: rasters on their own 600 s lattice (raster index = UT / RasterSpacing), linear in time at the point (no advected blend).
    //   Keyframe K (UT = K x 600) reads rasters k = 0 .. RastersPerKeyframe - 1 at UT K x 600 - 600 k.
    // RING: the GPU holds RingSize rasters, slot = raster index mod RingSize; sized from the production schedule: one keyframe's window plus
    //   the 2^n new rasters of each further held keyframe at the slowest full class R3 (DENSITY-RDF-CHECK D1).
    // TRAJECTORY DENSITY 1/9 (D-RDF-3 c): one trajectory per 3 x 3 grid-L0 texels: an equal-angle lattice of NodeN^2 nodes per face plus a
    //   TRACED ghost ring (the same faces), the arrival RH upsampled to grid L0 by manual bilinear on the face. ONE global density for 1x
    //   and every class R0-R3 (DENSITY-RDF-CHECK D4).
    // Manual bilinear everywhere (the GPU and the twins do the same arithmetic; no hardware filtering).
    internal static class RdfGrid
    {
        // GPF-1 item 1 (D-GF-11): raster 128 (7.4 km on Kerbin), nodes 170 (5.5 km), grid L0 512 (1.84 km); was 64 / 85 / 256
        internal const int RasterN = 128, RasterM = RasterN + 2;
        // per level: 6 faces x RasterM^2 texels (with the ghost ring)
        internal const int RasterTexels = 6 * RasterM * RasterM;
        // halves per raster: 3 levels x texels x 4
        internal const int RasterHalves = 3 * RasterTexels * 4;
        internal const float ScaleWind = 1f, ScaleW = 1000f, ScaleZeta = 1e4f;
        // the decode multiplies by the inverse (an exact float literal in both the HLSL and the twins: no division to be re-associated)
        internal const float InvScaleWind = 1f, InvScaleW = 1e-3f, InvScaleZeta = 1e-4f;
        internal const int SubPoints = 3;
        // the slowest full class (R3) and the held keyframes set the ring
        internal const int MaxClassLevel = 3;

        internal const int NodeN = 170, NodeM = NodeN + 2;
        internal const int NodeCount = 6 * NodeM * NodeM;
        // one trajectory per node and level, level-major: t = m x NodeCount + node
        internal const int Trajectories = 3 * NodeCount;

        // G6: the raster lattice (body s) of a schedule: the body's R0 keyframe step, PacksPerKeyframe pack steps (Kerbin 600 s)
        internal static double RasterSpacing(RdfSchedule sch)
        {
            return sch.Lattice * TimeBase.WeatherLattice.PacksPerKeyframe;
        }

        // THE RASTERS ONE KEYFRAME READS: ages 0 .. W, a stage at age reads k = floor(age / dk_0) and k + 1 (k + 1 only where the age is off
        // the raster lattice), so k = 0 .. ceil(W / dk_0)
        internal static int RastersPerKeyframe(RdfSchedule sch)
        {
            return (int)Math.Ceiling(sch.Window / RasterSpacing(sch)) + 1;
        }

        // THE RING: one keyframe's window + (Held - 1) x 2^MaxClassLevel new rasters (class R3 holds keyframes at t_a, t_a + dk_3, t_a + 2 dk_3)
        // G6 (DESIGN-GPU-FIELD 7.1): + RingMargin slots so a body whose rounded lattice gives a window one or two rasters longer than Kerbin's
        // still holds A, B and the next C at R3 (Kerbin 113 + 16 + 8 = 137)
        internal const int RingMargin = 8;

        internal static int RingSize(RdfSchedule sch)
        {
            return RastersPerKeyframe(sch) + (RdfKeyframePlan.Held - 1) * (1 << MaxClassLevel) + RingMargin;
        }

        // THE KEYFRAME'S RASTER INDEX on the schedule's raster lattice (refuses an off-lattice key UT: the twins and the GPU read the same
        // rasters)
        internal static long KeyIndex(double keyUt, RdfSchedule sch)
        {
            double spacing = RasterSpacing(sch);
            long k = (long)Math.Round(keyUt / spacing);
            if (k * spacing != keyUt) throw new ArgumentException("the gridded RDF needs a key UT on the " + spacing + " s lattice: " + keyUt, "keyUt");
            return k;
        }

        internal static int RingSlot(long rasterIndex, int ringSize)
        {
            long s = rasterIndex % ringSize;
            return (int)(s < 0 ? s + ringSize : s);
        }


        // ================================================================ face frames (P16 frame, z north)

        internal static readonly Vec3d[] FA =
            { new Vec3d(1, 0, 0), new Vec3d(-1, 0, 0), new Vec3d(0, 0, 1), new Vec3d(0, 0, -1), new Vec3d(0, 1, 0), new Vec3d(0, -1, 0) };
        internal static readonly Vec3d[] FE1 =
            { new Vec3d(0, -1, 0), new Vec3d(0, 1, 0), new Vec3d(1, 0, 0), new Vec3d(1, 0, 0), new Vec3d(1, 0, 0), new Vec3d(-1, 0, 0) };
        internal static readonly Vec3d[] FE2 =
            { new Vec3d(0, 0, 1), new Vec3d(0, 0, 1), new Vec3d(0, -1, 0), new Vec3d(0, 1, 0), new Vec3d(0, 0, 1), new Vec3d(0, 0, 1) };

        // the direction of the equal-angle face coordinate (col, row) of an n^2 face (texel centres at integers; the ghost ring at -1 and n)
        internal static Vec3d CubeDir(int face, int n, double col, double row)
        {
            double a = Math.Tan(Math.PI / 4.0 * ((col + 0.5) / n * 2.0 - 1.0)), b = Math.Tan(Math.PI / 4.0 * ((row + 0.5) / n * 2.0 - 1.0));
            return (FA[face] + FE1[face] * a + FE2[face] * b).Normalized();
        }

        internal static void LatLonOf(Vec3d p, out double lat, out double lon)
        {
            lat = Math.Atan2(p.Z, Math.Sqrt(p.X * p.X + p.Y * p.Y));
            lon = Math.Atan2(p.Y, p.X);
        }

        // the face of p (the largest axis component; the first face on a tie) and its continuous texel coordinate (centres at integers)
        internal static void CubeLocate(Vec3d p, int n, out int face, out double gx, out double gy, out double pa)
        {
            face = 0;
            pa = -2.0;
            for (int f = 0; f < 6; f++)
            {
                double d = Vec3d.Dot(p, FA[f]);
                if (d > pa)
                {
                    pa = d;
                    face = f;
                }
            }
            double u = Vec3d.Dot(p, FE1[face]) / pa, v = Vec3d.Dot(p, FE2[face]) / pa;
            gx = (Math.Atan(u) * 4.0 / Math.PI + 1.0) * 0.5 * n - 0.5;
            gy = (Math.Atan(v) * 4.0 / Math.PI + 1.0) * 0.5 * n - 0.5;
        }

        // bilinear corners on a ghost-ringed face: the lower corner (clamped to -1 .. n - 1) and the weights' fractions (clamped to 0 .. 1)
        internal static void Corners(int n, double gx, double gy, out int i0, out int j0, out double fx, out double fy)
        {
            i0 = (int)Math.Floor(gx);
            j0 = (int)Math.Floor(gy);
            if (i0 < -1) i0 = -1;
            if (i0 > n - 1) i0 = n - 1;
            if (j0 < -1) j0 = -1;
            if (j0 > n - 1) j0 = n - 1;
            fx = Clamp01(gx - i0);
            fy = Clamp01(gy - j0);
        }

        private static double Clamp01(double x) { return x < 0.0 ? 0.0 : (x > 1.0 ? 1.0 : x); }

        // ---- the float twins (the HLSL's operations; arcs through Fm.Atan2 = RdfAtan2)

        internal static readonly float[] FAf = { 1, 0, 0, -1, 0, 0, 0, 0, 1, 0, 0, -1, 0, 1, 0, 0, -1, 0 };
        internal static readonly float[] FE1f = { 0, -1, 0, 0, 1, 0, 1, 0, 0, 1, 0, 0, 1, 0, 0, -1, 0, 0 };
        internal static readonly float[] FE2f = { 0, 0, 1, 0, 0, 1, 0, -1, 0, 0, 1, 0, 0, 0, 1, 0, 0, 1 };

        // 2 n / pi and 0.5 n - 0.5: gx = atan(u) x LocateScale(n) + LocateOffset(n) (one multiply-add in the HLSL and here)
        internal static float LocateScale(int n) { return (float)(2.0 * n / Math.PI); }
        internal static float LocateOffset(int n) { return 0.5f * n - 0.5f; }

        internal static void CubeLocateF(float px, float py, float pz, int n, out int face, out float gx, out float gy, out float pa)
        {
            face = 0;
            pa = -2f;
            for (int f = 0; f < 6; f++)
            {
                float d = px * FAf[3 * f] + py * FAf[3 * f + 1] + pz * FAf[3 * f + 2];
                if (d > pa)
                {
                    pa = d;
                    face = f;
                }
            }
            float u = (px * FE1f[3 * face] + py * FE1f[3 * face + 1] + pz * FE1f[3 * face + 2]) / pa;
            float v = (px * FE2f[3 * face] + py * FE2f[3 * face + 1] + pz * FE2f[3 * face + 2]) / pa;
            gx = Fm.Atan2(u, 1f) * LocateScale(n) + LocateOffset(n);
            gy = Fm.Atan2(v, 1f) * LocateScale(n) + LocateOffset(n);
        }

        internal static void CornersF(int n, float gx, float gy, out int i0, out int j0, out float fx, out float fy)
        {
            i0 = (int)Math.Floor(gx);
            j0 = (int)Math.Floor(gy);
            if (i0 < -1) i0 = -1;
            if (i0 > n - 1) i0 = n - 1;
            if (j0 < -1) j0 = -1;
            if (j0 > n - 1) j0 = n - 1;
            fx = Fm.Clamp(gx - i0, 0f, 1f);
            fy = Fm.Clamp(gy - j0, 0f, 1f);
        }

        // ================================================================ IEEE half (round to nearest even), the GPU's f32tof16 / f16tof32

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        private struct Bits
        {
            [System.Runtime.InteropServices.FieldOffset(0)] internal float F;
            [System.Runtime.InteropServices.FieldOffset(0)] internal uint U;
        }

        internal static ushort ToHalf(float f)
        {
            uint x = new Bits { F = f }.U;
            uint sign = (x >> 16) & 0x8000u;
            int exp = (int)((x >> 23) & 0xFF);
            uint man = x & 0x7FFFFFu;
            if (exp == 0xFF) return (ushort)(sign | 0x7C00u | (man != 0 ? 0x200u : 0u));
            int e = exp - 127 + 15;
            if (e >= 0x1F) return (ushort)(sign | 0x7C00u);
            if (e <= 0)
            {
                // subnormal half (or zero): the mantissa with its hidden bit shifted right, rounded to nearest even
                if (e < -10) return (ushort)sign;
                uint m = man | 0x800000u;
                int shift = 14 - e;
                uint keep = m >> shift, rest = m & ((1u << shift) - 1u), halfway = 1u << (shift - 1);
                if (rest > halfway || (rest == halfway && (keep & 1u) != 0)) keep++;
                return (ushort)(sign | keep);
            }
            uint k = man >> 13, r = man & 0x1FFFu;
            uint h = sign | ((uint)e << 10) | k;
            if (r > 0x1000u || (r == 0x1000u && (k & 1u) != 0)) h++;
            return (ushort)h;
        }

        internal static float FromHalf(ushort h)
        {
            uint sign = (uint)(h & 0x8000) << 16;
            int exp = (h >> 10) & 0x1F;
            uint man = (uint)(h & 0x3FF);
            uint x;
            if (exp == 0)
            {
                if (man == 0) x = sign;
                else
                {
                    // subnormal: normalise
                    int e = -1;
                    do
                    {
                        e++;
                        man <<= 1;
                    } while ((man & 0x400u) == 0);
                    x = sign | (uint)(127 - 15 - e << 23) | ((man & 0x3FFu) << 13);
                }
            }
            else if (exp == 0x1F) x = sign | 0x7F800000u | (man << 13);
            else x = sign | (uint)(exp - 15 + 127 << 23) | (man << 13);
            return new Bits { U = x }.F;
        }

        // ================================================================ the trajectory nodes and the upsample to grid L0

        internal static int NodeIndex(int face, int row, int col) { return (face * NodeM + row + 1) * NodeM + col + 1; }

        internal static void NodeSplit(int node, out int face, out int row, out int col)
        {
            face = node / (NodeM * NodeM);
            int rest = node - face * NodeM * NodeM;
            row = rest / NodeM - 1;
            col = rest - (rest / NodeM) * NodeM - 1;
        }

        // the node's arrival (rad), in double
        internal static void NodeLatLon(int node, out double lat, out double lon)
        {
            int face, row, col;
            NodeSplit(node, out face, out row, out col);
            LatLonOf(CubeDir(face, NodeN, col, row), out lat, out lon);
        }

        // THE NODE ARRIVAL TABLE: (lat, lon) rad per node, double rounded to float (the GPU's _RdfArrival in the trace; the float twin starts
        // from the same values)
        // D-GF-41 (the remaining start frame): the nodes' table (NodeCount 177 504 nodes, a gnomonic split and two arcs each) is built once on a
        // pool thread - PrewarmNodeArrivalTable at the host's worker start - and shared read-only (1.4 MB); before, every generator start built
        // it on the main thread
        private static readonly object nodeTableGate = new object();
        private static System.Threading.Tasks.Task<float[]> nodeTable;

        internal static void PrewarmNodeArrivalTable() { NodeTableTask(); }

        private static System.Threading.Tasks.Task<float[]> NodeTableTask()
        {
            lock (nodeTableGate)
            {
                if (nodeTable == null || nodeTable.IsFaulted || nodeTable.IsCanceled)
                    nodeTable = System.Threading.Tasks.Task.Run(() => BuildNodeArrivalTable());
                return nodeTable;
            }
        }

        // the shared table (read only); a failed build is not kept: the next call builds again, the caller sees the build's own exception
        internal static float[] NodeArrivalTable()
        {
            System.Threading.Tasks.Task<float[]> t = NodeTableTask();
            try
            {
                return t.Result;
            }
            catch (System.AggregateException e) when (e.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }

        private static float[] BuildNodeArrivalTable()
        {
            var a = new float[2 * NodeCount];
            for (int i = 0; i < NodeCount; i++)
            {
                double la, lo;
                NodeLatLon(i, out la, out lo);
                a[2 * i] = (float)la;
                a[2 * i + 1] = (float)lo;
            }
            return a;
        }

        // the upsample's four nodes of grid-L0 texel t (b00, b10 = b00 + 1, b01 = b00 + NodeM, b11 = b01 + 1) and the fractions: both grids
        // are equal-angle on the same face, so the node coordinate is linear in the texel's: g = (col + 0.5) NodeN / 256 - 0.5
        internal static void UpsampleCorners(int texel, out int b00, out double fx, out double fy)
        {
            int face, row, col;
            L0Cube.Split(texel, out face, out row, out col);
            double gx = (col + 0.5) * NodeN / L0Cube.N - 0.5, gy = (row + 0.5) * NodeN / L0Cube.N - 0.5;
            int i0, j0;
            Corners(NodeN, gx, gy, out i0, out j0, out fx, out fy);
            b00 = NodeIndex(face, j0, i0);
        }

        internal static void UpsampleCornersF(int texel, out int b00, out float fx, out float fy)
        {
            int face, row, col;
            L0Cube.Split(texel, out face, out row, out col);
            float gx = (col + 0.5f) * NodeN / (float)L0Cube.N - 0.5f, gy = (row + 0.5f) * NodeN / (float)L0Cube.N - 0.5f;
            int i0, j0;
            CornersF(NodeN, gx, gy, out i0, out j0, out fx, out fy);
            b00 = NodeIndex(face, j0, i0);
        }

        // the bilinear of a node quantity (double); value(node) gives a node's value
        internal static double Upsample(int texel, Func<int, double> value)
        {
            int b00;
            double fx, fy;
            UpsampleCorners(texel, out b00, out fx, out fy);
            double w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
            double s = 0.0;
            // a node of weight 0 is not read (its value is irrelevant; the CPU need not trace it)
            if (w00 != 0.0) s += w00 * value(b00);
            if (w10 != 0.0) s += w10 * value(b00 + 1);
            if (w01 != 0.0) s += w01 * value(b00 + NodeM);
            if (w11 != 0.0) s += w11 * value(b00 + NodeM + 1);
            return s;
        }

        // the same bilinear of the node lattice at any point p (the accuracy samples between texel centres; at a texel centre equal to
        // Upsample up to rounding: both grids are equal-angle on the same face)
        internal static double UpsampleAt(Vec3d p, Func<int, double> value)
        {
            int face, i0, j0;
            double gx, gy, pa, fx, fy;
            CubeLocate(p, NodeN, out face, out gx, out gy, out pa);
            Corners(NodeN, gx, gy, out i0, out j0, out fx, out fy);
            int b00 = NodeIndex(face, j0, i0);
            double w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
            double s = 0.0;
            if (w00 != 0.0) s += w00 * value(b00);
            if (w10 != 0.0) s += w10 * value(b00 + 1);
            if (w01 != 0.0) s += w01 * value(b00 + NodeM);
            if (w11 != 0.0) s += w11 * value(b00 + NodeM + 1);
            return s;
        }

        // the float twin of the GPU upsample (every corner read, as the kernel)
        internal static float UpsampleF(int texel, Func<int, float> value)
        {
            int b00;
            float fx, fy;
            UpsampleCornersF(texel, out b00, out fx, out fy);
            float w00 = (1 - fx) * (1 - fy), w10 = fx * (1 - fy), w01 = (1 - fx) * fy, w11 = fx * fy;
            return w00 * value(b00) + w10 * value(b00 + 1) + w01 * value(b00 + NodeM) + w11 * value(b00 + NodeM + 1);
        }

        // the nodes a set of grid-L0 texels needs (weight > 0), sorted
        internal static int[] NodesFor(int[] texels)
        {
            var set = new System.Collections.Generic.SortedSet<int>();
            foreach (int t in texels)
            {
                int b00;
                double fx, fy;
                UpsampleCorners(t, out b00, out fx, out fy);
                if ((1 - fx) * (1 - fy) != 0.0) set.Add(b00);
                if (fx * (1 - fy) != 0.0) set.Add(b00 + 1);
                if ((1 - fx) * fy != 0.0) set.Add(b00 + NodeM);
                if (fx * fy != 0.0) set.Add(b00 + NodeM + 1);
            }
            var a = new int[set.Count];
            set.CopyTo(a);
            return a;
        }
    }
}
