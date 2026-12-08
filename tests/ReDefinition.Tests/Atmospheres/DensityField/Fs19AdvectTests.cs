using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // FS19 (1) the reduced advection phases (FieldAdvectPhase; D8, P10-v4 2.5, its A1 / A8 rows): the band displacement D enters every read of
    // the field as a remainder reduced in double, so the field at UT 1e9 s moves exactly as at UT 0 and the result depends on UT only through
    // pure functions. Twin only (the GPU gets the same floats, FieldScene.SetTime).
    [TestClass]
    public class Fs19AdvectTests
    {
        private const int Points = 1500;

        // the Cu layer at a forced cover (the cover is read at the current position, never displaced; forcing it isolates the displaced reads)
        private static float[] Run(DensityFieldSlice f, Func<int, float[]> point, double de, double dn)
        {
            var o = new float[Points];
            float[] keep = f.ForcedCover;
            f.ForcedCover = new[] { 0.45f, 0f };
            try
            {
                f.SetDisplacement(0, de, dn);
                for (int i = 0; i < Points; i++)
                {
                    float[] p = point(i);
                    float clear;
                    CoverageSample s = f.Sample(p[0], p[1], p[2], p[3], 0f, 0f, 0f, 1f, 0f, out clear);
                    o[i] = s.CVol;
                }
            }
            finally
            {
                f.ForcedCover = keep;
                f.SetAdvectionUt(0.0);
            }
            return o;
        }

        private static float[][] Cloud(DensityFieldSlice f, int seed)
        {
            FieldType cu = f.Types[0];
            var r = new Random(seed);
            float[] ws = { 0.5f, 2f, 16f, 120f };
            var pts = new float[Points][];
            for (int i = 0; i < Points; i++)
            {
                // quarter-metre positions (exact floats, so p - D below is exact)
                float x = (float)Math.Round(r.NextDouble() * 6000.0 - 3000.0) * 0.25f * 4f, y = (float)Math.Round(r.NextDouble() * 6000.0 - 3000.0);
                float z = cu.BaseM + (float)r.NextDouble() * (cu.TopM - cu.BaseM);
                pts[i] = new[] { x, y, z, ws[i % ws.Length] };
            }
            return pts;
        }

        private static void Compare(float[] a, float[] b, out double mean, out double max, out int bad)
        {
            mean = 0.0;
            max = 0.0;
            bad = 0;
            for (int i = 0; i < a.Length; i++)
            {
                double d = Math.Abs(a[i] - b[i]);
                mean += d / a.Length;
                max = Math.Max(max, d);
                if (d > 0.02) bad++;
            }
            int cloudy = 0, edge = 0;
            foreach (float v in a)
            {
                if (v > 0f) cloudy++;
                if (v > 0f && v < 1f) edge++;
            }
            Console.WriteLine("FS19 points cloudy " + cloudy + " partial " + edge + " of " + a.Length);
            Assert.IsTrue(cloudy > a.Length / 20 && edge > a.Length / 50, "too few cloudy points for the check");
        }

        // A translation: the field displaced by D at p equals the static field at p - D (exact floats, small D). This checks the phase
        // arithmetic (signs, rotations, lattice split, warp) of every read against the plain coordinate shift.
        [TestMethod]
        public void TheReducedPhasesMoveTheFieldLikeATranslation()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float[][] pts = Cloud(f, 19);
            double[][] shifts = { new[] { 3071.5, -1234.25 }, new[] { -177.75, 911.0 }, new[] { 25.125, 6.5 } };
            foreach (double[] d in shifts)
            {
                float[] moved = Run(f, i => pts[i], d[0], d[1]);
                float[] still = Run(f, i => new[] { pts[i][0] - (float)d[0], pts[i][1] - (float)d[1], pts[i][2], pts[i][3] }, 0.0, 0.0);
                double mean, max;
                int bad;
                Compare(moved, still, out mean, out max, out bad);
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "FS19 translation D ({0}, {1}): mean |d| {2:E2} max |d| {3:E2} > 0.02: {4}",
                    d[0], d[1], mean, max, bad));
                Assert.IsTrue(mean < 1e-4 && bad <= Points / 200, "the displaced field is not the shifted static field");
            }
        }

        // P10 A8 (long UT) and A1 (purity) on the twin: at UT 1e9 s (D = wind x 1e9, ~7e9 m) a further shift by Delta equals the shift of the
        // points by -Delta at the same UT (the field still moves exactly; the old float wind x time had a spacing of 512-1024 m there), over
        // shifts that cross many lattice cells and texture periods of every read (no jump at a wrap); the phases are a pure function of UT
        // (random order, twice: bitwise).
        [TestMethod]
        public void TheFieldAtUt1e9MovesWithoutJumpsAndThePhasesArePure()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldType cu = f.Types[0];
            double ut = 1e9, de = cu.WindEastMs * ut, dn = cu.WindNorthMs * ut;
            float[][] pts = Cloud(f, 23);
            float[] baseRun = Run(f, i => pts[i], de, dn);
            double[] steps = { 0.25, 3.0, 47.5, 311.0, 2048.0 };
            foreach (double s in steps)
            {
                double ex = cu.WindEastMs / Math.Sqrt(cu.WindEastMs * cu.WindEastMs + cu.WindNorthMs * cu.WindNorthMs);
                double ny = cu.WindNorthMs / Math.Sqrt(cu.WindEastMs * cu.WindEastMs + cu.WindNorthMs * cu.WindNorthMs);
                float dx = (float)(Math.Round(ex * s * 4.0) / 4.0), dy = (float)(Math.Round(ny * s * 4.0) / 4.0);
                float[] moved = Run(f, i => pts[i], de + dx, dn + dy);
                float[] back = Run(f, i => new[] { pts[i][0] - dx, pts[i][1] - dy, pts[i][2], pts[i][3] }, de, dn);
                double mean, max;
                int bad;
                Compare(moved, back, out mean, out max, out bad);
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "FS19 UT 1e9 shift {0} m ({1}, {2}): mean |d| {3:E2} max |d| {4:E2} > 0.02: {5}",
                    s, dx, dy, mean, max, bad));
                Assert.IsTrue(mean < 1e-4 && bad <= Points / 200, "the field at UT 1e9 does not move as a translation");
            }
            // purity: the same UTs in two random orders give the same phases bit for bit; the field at UT 1e9 is the same after them
            var r = new Random(5);
            var uts = new double[200];
            for (int i = 0; i < uts.Length; i++) uts[i] = i == 0 ? 1e9 : Math.Floor(r.NextDouble() * 1e9 * 64.0) / 64.0;
            var first = new float[uts.Length][];
            var pack = new float[FieldAdvectPhase.Rows * 4];
            for (int pass = 0; pass < 2; pass++)
            {
                int[] order = new int[uts.Length];
                for (int i = 0; i < order.Length; i++) order[i] = i;
                for (int i = order.Length - 1; i > 0; i--)
                {
                    int j = r.Next(i + 1), t = order[i];
                    order[i] = order[j];
                    order[j] = t;
                }
                foreach (int k in order)
                {
                    f.SetAdvectionUt(uts[k]);
                    cu.Phase.Pack(pack, 0);
                    if (pass == 0) first[k] = (float[])pack.Clone();
                    else
                        for (int c = 0; c < pack.Length; c++)
                            Assert.AreEqual(BitConverter.ToInt32(BitConverter.GetBytes(first[k][c]), 0), BitConverter.ToInt32(BitConverter.GetBytes(pack[c]), 0),
                                "phase " + c + " at UT " + uts[k].ToString("R", CultureInfo.InvariantCulture));
                }
            }
            f.SetAdvectionUt(0.0);
            float[] again = Run(f, i => pts[i], de, dn);
            for (int i = 0; i < Points; i++) Assert.AreEqual(baseRun[i], again[i], 0f, "the field at UT 1e9 changed after other UTs");
            // every reduced value is small (the GPU never sees a large coordinate)
            f.SetAdvectionUt(ut);
            cu.Phase.Pack(pack, 0);
            f.SetAdvectionUt(0.0);
            for (int c = 0; c < pack.Length; c++)
            {
                bool cell = c == 2 || c == 3 || (c >= 12 && c < 32 && (c % 4) >= 2);
                bool warp = c == 8 || c == 9;
                float lim = cell ? FieldAdvectPhase.AdvCells : (warp ? 0.5f * (float)f.Map.WarpPeriodM + 1f : 4000f);
                Assert.IsTrue(Math.Abs(pack[c]) <= lim, "phase " + c + " = " + pack[c]);
            }
        }

        // The periodic warp: the stub map's warp channel repeats with the map's size (the wrapped read is continuous across the map edge) and
        // keeps the FS18 values inside |x|, |y| < (cells / 2 - 1) cell.
        [TestMethod]
        public void TheWarpChannelIsPeriodicAndKeepsItsInterior()
        {
            const double period = FieldWeatherMap.DefaultSize * (double)FieldWeatherMap.DefaultTexelM;
            var r = new Random(3);
            for (int i = 0; i < 2000; i++)
            {
                float x = (float)(r.NextDouble() * 1000000.0 - 500000.0), y = (float)(r.NextDouble() * 1000000.0 - 500000.0);
                float a = FieldWeatherMap.FbmPeriodic(x, y, FieldWeatherMap.WarpCellM, 7u, period);
                float b = FieldWeatherMap.FbmPeriodic(x + (float)period, y - (float)period, FieldWeatherMap.WarpCellM, 7u, period);
                Assert.AreEqual(a, b, 2e-4f, "not periodic at " + x + ", " + y);
                if (Math.Abs(x) < 500000f && Math.Abs(y) < 500000f)
                    Assert.AreEqual(FieldWeatherMap.Fbm(x, y, FieldWeatherMap.WarpCellM, 7u), a, 0f, "interior changed at " + x + ", " + y);
            }
            Assert.AreEqual(period, DensityFieldSliceTests.Field.Map.WarpPeriodM, 0.0);
            Assert.AreEqual(5, FieldAdvectPhase.Cell(5, 0f));
            Assert.AreEqual(-3, FieldAdvectPhase.Cell(-3, 0f));
            Assert.AreEqual(FieldAdvectPhase.Cell(12, 7f), FieldAdvectPhase.Cell(12 + 65536, 7f));
            Assert.AreEqual(FieldAdvectPhase.Cell(-40000, 65535f), FieldAdvectPhase.Cell(-40000 + 3 * 65536, 65535f));
        }

        // ---------------------------------------------------------------- FS19 review (7a): the wrap of every read, crossed on purpose

        // One wrap case: D placed 0.25 m before the wrap of one read's phase (along east or north); the probe's value must jump across it
        // between D and D + 0.5 m (the wrap is really crossed), and the field displaced by D + 0.5 m must equal the field at D with the points
        // shifted by -0.5 m (exact floats): a translation across the wrap, no seam.
        private static void WrapCase(string name, DensityFieldSlice f, float[][] pts, double de, double dn, bool east,
            Func<FieldAdvectPhase, double> probe, Func<double, double, bool> crossed)
        {
            FieldType cu = f.Types[0];
            float dx = east ? 0.5f : 0f, dy = east ? 0f : 0.5f;
            double ae = de - 0.5 * dx, an = dn - 0.5 * dy;
            f.SetDisplacement(0, ae, an);
            double pa = probe(cu.Phase);
            f.SetDisplacement(0, ae + dx, an + dy);
            double pb = probe(cu.Phase);
            f.SetAdvectionUt(0.0);
            Assert.IsTrue(crossed(pa, pb), name + ": the wrap is not crossed (" + pa.ToString("R", CultureInfo.InvariantCulture) + " -> "
                + pb.ToString("R", CultureInfo.InvariantCulture) + ")");
            float[] moved = Run(f, i => pts[i], ae + dx, an + dy);
            float[] back = Run(f, i => new[] { pts[i][0] - dx, pts[i][1] - dy, pts[i][2], pts[i][3] }, ae, an);
            double mean, max;
            int bad;
            Compare(moved, back, out mean, out max, out bad);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "FS19 wrap {0}: D ({1:R}, {2:R}) phase {3:R} -> {4:R}: mean |d| {5:E2} max |d| {6:E2} > 0.02: {7}",
                name, ae, an, pa, pb, mean, max, bad));
            Assert.IsTrue(mean < 1e-4 && bad <= Points / 200, name + ": the field does not move as a translation across the wrap");
        }

        private static bool Jump(double a, double b, double size)
        {
            return Math.Abs(a - b) > 0.9 * size;
        }

        // the displacement (de, dn) whose footprint-frame position is (fx, fy) (the inverse of FieldAdvectPhase.Reduce's rotation and scale)
        private static void FromFoot(FieldType t, double fx, double fy, out double de, out double dn)
        {
            float cf, sf;
            DensityFieldSlice.RotCosSin(DensityFieldSlice.RotFDeg, out cf, out sf);
            // the float cos / sin are not exactly unit: divide by c^2 + s^2 (else D is off by ~1e-8 |D|, metres at 1e8 m)
            double c = cf, s = sf, n = c * c + s * s, x = fx / t.FootScale, y = fy / t.FootScale;
            de = (c * x + s * y) / n;
            dn = (-s * x + c * y) / n;
        }

        // the displacement whose billow read r position is (u, v) read units (Reduce's per-read rotation and period)
        private static void FromBillow(FieldType t, int r, double u, double v, out double de, out double dn)
        {
            bool turret = r == DensityFieldSlice.BillowOctaves;
            float per = turret ? t.BillowPeriodM * DensityFieldSlice.TurretPeriodScale : t.BillowPeriodM * DensityFieldSlice.BillowScale[r];
            double deg = turret ? DensityFieldSlice.TurretRotDeg : DensityFieldSlice.BillowRotDeg[r];
            double ra = deg * Math.PI / 180.0, rc = Math.Cos(ra), rs = Math.Sin(ra);
            de = (rc * u + rs * v) * per;
            dn = (-rs * u + rc * v) * per;
        }

        // the lattice coordinate lu whose skewed cell shift (at lv 0) sits on the tie between 65536 m - 1 and 65536 m (65535 -> 0)
        private static double LatticeTie(int m)
        {
            const double F2 = 0.36602540378443865;
            return (65536.0 * m - 0.5) / (1.0 + F2);
        }

        // P10 A8 / R11 at every wrap: the footprint texture (9.7 km period), the modulation texture, the footprint lattice's cell shift
        // 65535 -> 0, the warp (the map's 1024 km), and per billow read (octaves 0-3, the turret) the plain phase; the lattice cell shift of
        // octave 0 and the turret.
        [TestMethod]
        public void EveryReadMovesAsATranslationAcrossItsWrap()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldType cu = f.Types[0];
            FootprintField foot = f.Foot;
            Assert.IsNotNull(foot);
            Assert.IsTrue(foot.ModPeriodM > 0f, "the product field has a modulation texture");
            float[][] pts = Cloud(f, 29);
            double de, dn;
            Func<double, double, bool> uvJump = (a, b) => Jump(a, b, 1.0);
            // the footprint texture: fx / P on k + 1/2
            double invP = 1f / foot.PeriodM;
            FromFoot(cu, 1001.5 / invP, 0.3 / invP, out de, out dn);
            WrapCase("foot texture", f, pts, de, dn, true, p => p.FootTu, uvJump);
            // the modulation texture
            double invM = 1f / foot.ModPeriodM;
            FromFoot(cu, 37.5 / invM, -0.2 / invM, out de, out dn);
            WrapCase("modulation", f, pts, de, dn, true, p => p.ModU, uvJump);
            // the footprint lattice: the cell shift k across 65535 -> 0
            double grid = foot.GridM;
            FromFoot(cu, LatticeTie(2) * grid, 0.0, out de, out dn);
            WrapCase("foot lattice k", f, pts, de, dn, true, p => p.FootKi, (a, b) => a == 65535.0 && b == 0.0);
            // the warp: the map period
            double mp = f.Map.WarpPeriodM;
            Assert.IsTrue(mp > 0.0);
            WrapCase("warp", f, pts, 3.5 * mp, 0.2 * mp, true, p => p.WarpX, (a, b) => Jump(a, b, mp));
            WrapCase("warp north", f, pts, -0.1 * mp, -7.5 * mp, false, p => p.WarpY, (a, b) => Jump(a, b, mp));
            // the billow reads: the plain phase of each, the lattice cell shift of octave 0 and the turret
            for (int r = 0; r < FieldAdvectPhase.BillowReads; r++)
            {
                int rr = r;
                FromBillow(cu, r, 4001.5, 0.35, out de, out dn);
                WrapCase("billow " + r + " plain", f, pts, de, dn, true, p => p.BPu[rr], uvJump);
            }
            foreach (int r in new[] { 0, DensityFieldSlice.BillowOctaves })
            {
                int rr = r;
                FromBillow(cu, r, LatticeTie(1) * BillowVolume.GridTiles, 0.0, out de, out dn);
                WrapCase("billow " + r + " lattice k", f, pts, de, dn, true, p => p.BKi[rr],
                    (a, b) => (a == 65535.0 && b == 0.0) || (a == 0.0 && b == 65535.0));
            }
        }

        // ---------------------------------------------------------------- FS19 review (7b): P10 A1 at full scale

        // P10 A1: 10 000 lattice UTs (multiples of 1/64 s up to 1e9 s, with 0 and 1e9) in random order through the field's own path
        // (SetAdvectionUt), and again in another random order through FRESH FieldAdvectPhase instances that share no state with the first:
        // every packed phase of every type bitwise equal.
        [TestMethod]
        public void ThePhasesOf10000UtsArePureAcrossIndependentInstances()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            int nt = f.Types.Length, len = FieldAdvectPhase.Rows * 4;
            var r = new Random(1009);
            var uts = new double[10000];
            for (int i = 0; i < uts.Length; i++) uts[i] = i == 0 ? 0.0 : (i == 1 ? 1e9 : Math.Floor(r.NextDouble() * 1e9 * 64.0) / 64.0);
            Func<int[]> shuffled = () =>
            {
                var o = new int[uts.Length];
                for (int i = 0; i < o.Length; i++) o[i] = i;
                for (int i = o.Length - 1; i > 0; i--)
                {
                    int j = r.Next(i + 1), t = o[i];
                    o[i] = o[j];
                    o[j] = t;
                }
                return o;
            };
            var first = new float[uts.Length][];
            foreach (int k in shuffled())
            {
                f.SetAdvectionUt(uts[k]);
                first[k] = new float[nt * len];
                for (int t = 0; t < nt; t++) f.Types[t].Phase.Pack(first[k], t * len);
            }
            f.SetAdvectionUt(0.0);
            var fresh = new FieldAdvectPhase[nt];
            for (int t = 0; t < nt; t++) fresh[t] = new FieldAdvectPhase();
            double mp = f.Map.WarpPeriodM;
            var pack = new float[nt * len];
            int compared = 0;
            foreach (int k in shuffled())
            {
                for (int t = 0; t < nt; t++)
                {
                    FieldType ft = f.Types[t];
                    fresh[t].Reduce(f, ft, ft.WindEastMs * uts[k], ft.WindNorthMs * uts[k], mp);
                    fresh[t].Pack(pack, t * len);
                }
                for (int c = 0; c < pack.Length; c++)
                {
                    if (BitConverter.ToInt32(BitConverter.GetBytes(first[k][c]), 0) != BitConverter.ToInt32(BitConverter.GetBytes(pack[c]), 0))
                        Assert.Fail("phase " + c + " at UT " + uts[k].ToString("R", CultureInfo.InvariantCulture) + ": " + first[k][c].ToString("R", CultureInfo.InvariantCulture)
                            + " vs " + pack[c].ToString("R", CultureInfo.InvariantCulture));
                    compared++;
                }
            }
            Console.WriteLine("FS19 A1: " + uts.Length + " UTs, " + nt + " types, " + compared + " phase values bitwise equal across two independent instances");
        }

        // ---------------------------------------------------------------- FS19 review (4): the input guard

        [TestMethod]
        public void ANonFiniteUtOrDisplacementIsRejectedAndTheLastPhasesStay()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldType cu = f.Types[0];
            int len = FieldAdvectPhase.Rows * 4;
            var keep = new float[len];
            var now = new float[len];
            var lines = new System.Collections.Generic.List<string>();
            Action<string> keepWarn = DensityFieldSlice.AdvectWarn;
            DensityFieldSlice.AdvectWarn = lines.Add;
            try
            {
                f.SetAdvectionUt(12345.5);
                cu.Phase.Pack(keep, 0);
                int rejects = f.AdvectRejects;
                foreach (double bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity, 2e15 })
                {
                    f.SetAdvectionUt(bad);
                    f.SetDisplacement(0, bad, 0.0);
                    f.SetDisplacement(0, 0.0, bad);
                    cu.Phase.Pack(now, 0);
                    for (int c = 0; c < len; c++)
                        Assert.AreEqual(BitConverter.ToInt32(BitConverter.GetBytes(keep[c]), 0), BitConverter.ToInt32(BitConverter.GetBytes(now[c]), 0),
                            "phase " + c + " changed by " + bad.ToString("R", CultureInfo.InvariantCulture));
                    Assert.AreEqual(12345.5, f.AdvectionUt, 0.0);
                }
                Assert.AreEqual(rejects + 12, f.AdvectRejects);
                int logged = Math.Max(0, Math.Min(DensityFieldSlice.AdvectWarnMax, rejects + 12) - rejects);
                Assert.AreEqual(logged, lines.Count, "log lines");
                foreach (string line in lines) Assert.IsTrue(line.Contains("rejected"), line);
                foreach (float v in keep) Assert.IsFalse(float.IsNaN(v) || float.IsInfinity(v));
            }
            finally
            {
                DensityFieldSlice.AdvectWarn = keepWarn;
                f.SetAdvectionUt(0.0);
            }
        }
    }
}
