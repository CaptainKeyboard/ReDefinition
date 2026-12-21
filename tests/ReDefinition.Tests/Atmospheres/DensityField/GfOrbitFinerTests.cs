using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.MoistureTests;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // D-GF-58 (ORBIT-FINER-DESIGN.md, ORBIT-FINER-DESIGN-CHECK.md): A, the far weather read at ReadK px per chain texel (the light fill and
    // GPF-3's production keys on lambda_8), and B, the far soft mean ramping back to the 2 w box from w1 300 m.
    [TestClass]
    public class GfOrbitFinerTests
    {
        private static string F(double v) { return v.ToString("0.####", CultureInfo.InvariantCulture); }

        private static int Bits(float v) { return BitConverter.ToInt32(BitConverter.GetBytes(v), 0); }

        // the k20 poses' pixel angle at native 1920 x 1080, vertical FOV 60 deg (2 tan 30 deg / 1080), and the empty skip's look-ahead
        // (CloudFieldDome.cginc FieldChainBound's wFar = wF + theta x FS_EMPTY_CLEAR_MAX_M)
        private const double Theta = 2.0 * 0.57735026918962573 / 1080.0;
        private const double ClearMaxM = 1e4;

        // the farthest slant each flight pose can see (m): flight_3km and flight_20km D_vis (ORBIT-FINER-DESIGN-CHECK F4, F8); low_above and
        // ground_up the 12 km shell's horizon from the layer (sqrt(2 R 12 km) = 120 km)
        private static readonly string[] FlightPoses = { "flight_3km", "flight_20km", "low_above", "ground_up" };
        private static readonly double[] FlightSlantM = { 180e3, 275e3, 120e3, 120e3 };

        private static FieldChainRead StripedChain()
        {
            // an analytic weather on the game's chain size (L0Cube.N, 1.84 km texels) with structure from ~2.5 km to the face, so a read at
            // another level shows
            FieldChainRead r = FieldChainRead.FromFunction(L0Cube.N, (x, y, z, c, h) =>
            {
                double a = 0.5 + 0.25 * Math.Sin(97.0 * x) + 0.25 * Math.Sin(311.0 * y + 1.3 * z);
                double d = 0.5 + 0.3 * Math.Sin(53.0 * z + 0.7) + 0.2 * Math.Sin(1490.0 * x * y);
                c[0] = Math.Max(0.0, Math.Min(1.0, a));
                c[1] = Math.Max(0.0, Math.Min(1.0, d));
                h[0] = c[0] * (1200.0 + 300.0 * x);
                h[1] = c[1] * (800.0 + 200.0 * y);
            });
            r.SetFrame(S0MarchPoses.Place, 1200f, 800f);
            return r;
        }

        // A on the flight poses: every march read (the chain's level and the read's four values) is bit for bit today's (ReadK 8) for every
        // footprint a flight pose produces at native 1080p (w <= theta x D_vis: 294 m at flight_20km; the read leaves level 0 at lambda
        // 0.375, w 298 m, so lambda itself is 0 now and 0 .. 0.35 before, both read level 0); the empty skip's bound reads the same first
        // level and the same or fewer last levels (F4: the far band of flight_20km gets cheaper). The x1.5 render footprint (an upscaler)
        // is printed: there flight_20km's horizon changes level (F4, named).
        [TestMethod]
        public void FlightPosesReadTheChainExactlyAsBefore()
        {
            FieldChainRead r = StripedChain();
            float texel = (float)(0.5 * Math.PI * S0MarchPoses.Place.RadiusM / r.N);
            var rnd = new Random(58);
            var a4 = new float[4];
            var b4 = new float[4];
            float[] hi = new float[2], lo = new float[2], dLo = new float[2], dHi = new float[2];
            float keep = FieldChainRead.ReadKOverride;
            try
            {
                for (int p = 0; p < FlightPoses.Length; p++)
                {
                    int n = 0, fewer = 0, lamDiff = 0;
                    for (int i = 0; i <= 4000; i++)
                    {
                        double slant = FlightSlantM[p] * i / 4000.0;
                        float wF = (float)(Theta * slant), wFar = (float)(Theta * (slant + ClearMaxM));
                        float x = (float)(rnd.NextDouble() - 0.5) * 2e5f, y = (float)(rnd.NextDouble() - 0.5) * 2e5f;
                        FieldChainRead.ReadKOverride = 8f;
                        r.SetFrame(S0MarchPoses.Place, 1200f, 800f);
                        float lamOld = r.Lambda(wF), readOld = FieldChainRead.ReadLevel(lamOld);
                        r.Sample(x, y, wF, a4);
                        float eOld;
                        int l0Old, l1Old;
                        r.Bound(x, y, wF, wFar, hi, lo, dLo, dHi, out eOld, out l0Old, out l1Old);
                        FieldChainRead.ReadKOverride = float.NaN;
                        r.SetFrame(S0MarchPoses.Place, 1200f, 800f);
                        float lamNew = r.Lambda(wF), readNew = FieldChainRead.ReadLevel(lamNew);
                        r.Sample(x, y, wF, b4);
                        float eNew;
                        int l0New, l1New;
                        r.Bound(x, y, wF, wFar, hi, lo, dLo, dHi, out eNew, out l0New, out l1New);
                        Assert.AreEqual(Bits(readOld), Bits(readNew),
                            FlightPoses[p] + " read level at w " + F(wF) + ": " + F(readOld) + " -> " + F(readNew));
                        for (int k = 0; k < 4; k++)
                            Assert.AreEqual(Bits(a4[k]), Bits(b4[k]), FlightPoses[p] + " read " + k + " at w " + F(wF));
                        Assert.AreEqual(l0Old, l0New, FlightPoses[p] + " bound first level at w " + F(wF));
                        Assert.IsTrue(l1New <= l1Old, FlightPoses[p] + " bound last level at w " + F(wF) + ": " + l1Old + " -> " + l1New);
                        if (l1New < l1Old) fewer++;
                        if (lamOld != lamNew) lamDiff++;
                        n++;
                    }
                    // the upscaler case (render footprint x 1.5, DLSS Quality): reads that change level, named not gated
                    int up = 0;
                    for (int i = 0; i <= 4000; i++)
                    {
                        float wF = (float)(1.5 * Theta * FlightSlantM[p] * i / 4000.0);
                        float oldL = FieldChainRead.ReadLevel((float)Math.Max(0.0, Math.Log(Math.Max(wF * 8f / texel, 1e-6f), 2.0)));
                        float newL = FieldChainRead.ReadLevel((float)Math.Max(0.0, Math.Log(Math.Max(wF * FieldChainRead.ReadK / texel, 1e-6f), 2.0)));
                        if (oldL != newL) up++;
                    }
                    Console.WriteLine(FlightPoses[p] + ": w <= " + F(Theta * FlightSlantM[p]) + " m, " + n + " reads identical (lambda itself differs in " + lamDiff
                                      + ", all at read level 0), bound with fewer levels in " + fewer + "; at x1.5 render footprint " + up + " of 4001 read levels change");
                }
            }
            finally
            {
                FieldChainRead.ReadKOverride = keep;
                r.SetFrame(S0MarchPoses.Place, 1200f, 800f);
            }
        }

        // F1: the light volume's fill reads lambda_8 at every footprint (bit for bit today's), and the binding's _FsChainBase.z is today's
        // _FsChain.w (8 / L0 texel), its _FsChain.w the far read's k / L0 texel; the production key is lambda_8 (F3).
        [TestMethod]
        public void TheLightFillAndTheProductionKeepTheK8Rule()
        {
            FieldChainRead r = StripedChain();
            double texel = 0.5 * Math.PI * S0MarchPoses.Place.RadiusM / r.N;
            bool keepFill = DensityFieldSlice.FillQuery;
            try
            {
                for (int i = 0; i <= 2000; i++)
                {
                    float wF = (float)(Math.Pow(2.0, 20.0 * i / 2000.0) - 1.0);
                    float old = (float)Math.Max(0.0, Math.Min(r.Levels - 1, Math.Log(Math.Max(wF * (float)(8.0 / texel), 1e-6f), 2.0)));
                    DensityFieldSlice.FillQuery = true;
                    float fill = r.Lambda(wF);
                    DensityFieldSlice.FillQuery = false;
                    float read = r.Lambda(wF);
                    Assert.AreEqual(Bits(old), Bits(fill), "fill lambda at w " + F(wF));
                    float expect = (float)Math.Max(0.0, Math.Min(r.Levels - 1, Math.Log(Math.Max(wF * (float)(FieldChainRead.ReadK / texel), 1e-6f), 2.0)));
                    Assert.AreEqual(expect, read, 0f, "read lambda at w " + F(wF));
                    Assert.IsTrue(read <= fill, "the read is never coarser than the fill at w " + F(wF));
                }
            }
            finally
            {
                DensityFieldSlice.FillQuery = keepFill;
            }
            UnityEngine.Vector4[] u = FieldChainBinding.Uniforms(true, r.N, S0MarchPoses.Place, 1200f, 800f);
            Assert.AreEqual(r.LambdaPerM, u[0].w, 0f, "_FsChain.w = LambdaPerM");
            Assert.AreEqual(r.LambdaPerM8, u[5].z, 0f, "_FsChainBase.z = LambdaPerM8");
            Assert.AreEqual((float)(8.0 / texel), u[5].z, 0f, "_FsChainBase.z = today's 8 / L0 texel");
            // the production key: lambda_8 (l0* where < 2 at slant < 860 km; D-GF-12 (1))
            Assert.AreEqual(2.0, FieldChainRead.ProductionLambda(texel / 2.0, texel), 1e-12);
            Assert.AreEqual(0.0, FieldChainRead.ProductionLambda(texel / 8.0, texel), 1e-12);
        }

        // B: the far soft factor is bit for bit today's up to w1 (300 m at W-v 3.5: every flight pose, 300 km nadir), falls to 1 (the 2 w
        // Nyquist box) at 2 w1 (the limb, the map, 5 000 km), continuous between.
        [TestMethod]
        public void TheFarSoftMeanReturnsToTheNyquistBoxAboveW1()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldType t = f.Types[0];
            float w0 = DensityFieldSlice.FarSoftK * (float)f.Foot.LambdaMinM / f.Types[0].FootScale, w1 = w0 * (DensityFieldSlice.FarSoftDownK / DensityFieldSlice.FarSoftK);
            Console.WriteLine("w0 " + F(w0) + " m, w1 " + F(w1) + " m");
            Assert.IsTrue(w1 > 295f && w1 < 305f, "w1 " + F(w1) + " m: above flight_20km's horizon 294 m");
            float prev = f.FarSoftFactor(t, 1f);
            for (int i = 0; i <= 4000; i++)
            {
                float w = 1f + 2999f * i / 4000f;
                float x = FieldType.Clamp01((float)(Math.Log(Math.Max(w, 1e-6f) / w0) / Math.Log(2.0)));
                float old = (float)Math.Pow(0.5f * DensityFieldSlice.FarSoftN, x * x * (3f - 2f * x));
                float now = f.FarSoftFactor(t, w);
                if (w <= w1) Assert.AreEqual(Bits(old), Bits(now), "w " + F(w));
                if (w >= 2f * w1) Assert.AreEqual(1f, now, 1e-6f, "w " + F(w));
                // steps of 0.75 m: today's ramp at w0 .. 2 w0 moves up to 0.021 per step, the new one less
                Assert.IsTrue(Math.Abs(now - prev) < 0.03f, "continuous at w " + F(w));
                prev = now;
            }
        }

        // ---------------------------------------------------------------- A on the real weather cover (check F5)

        // A's gate on the cover dump (GfOrbitCoverExplore G: the regime pass's L0 cover, gridded RDF double reference + RegimeTexel.Diagnose,
        // key UT 14 086 800): the block is put on its face of an L0Cube.N chain (outside 0), the chain's box mips built, and the twin read
        // (FieldChainRead.SampleUv: lambda, brilinear level, bilinear, clamp, cut) taken over the block's interior (a margin of two level-4 texels).
        // (a) F3: the region mean of the read low cover 1 - (1 - Cu)(1 - deck) at the pure levels 0 .. 4: <= 2 % relative between any two.
        //     The far share is calibrated to its cover per footprint (CalibrateThreshold), so the read cover's region mean is the realised one's.
        // (b) an edge moves <= 1 px at a level change: the iso-lines c 0.2 / 0.5 / 0.8 of the low cover between the partner levels l and l + 1
        //     (pure reads), Fs7FieldTests.EdgeMoves' estimator (crossings along rows and columns, nearest partner within 8 px), in pixels of the
        //     footprint where the read crosses lambda l + 0.5. On the dump the L0 cover carries content down to the texel (G: 0.8 x the
        //     k^-8/3 law at 1.8 km), so a level change removes the octave at the finer texel and those features' crossings move by up to half a
        //     coarse texel or vanish (p95 2-7 px at ReadK and at k 8 alike, capped by the 8 px match): the gate (GF-ORBIT2 check F2) is the
        //     median move <= 1 px at ReadK per level change and iso value, p95 printed; the max <= 1 px bar is gated on the isolated
        //     weather-scale edge (AWeatherEdgeMovesAtMostOnePixelAtALevelChange), the case the check's estimate (<= 0.3 px) is about.
        [TestMethod]
        public void TheFarReadKeepsCoverAndEdgesAcrossLevelsOnTheWeatherDump()
        {
            int bn = 256;
            Skeleton s = P19RdfTests.Kerbin();
            double lv = CoverUnion.DecorrelationLengthM(s.Body.Sheet);
            double utA = P19RdfTests.KeyUts(16, 2121)[0], utB = utA + s.Body.Lattice.KeyframeSeconds;
            var cache = new RdfGridRasterCache(s);
            var cpuA = new RdfGridCpu(s, utA, cache.Get);
            var cpuB = new RdfGridCpu(s, utB, cache.Get);
            SkeletonSnapshot snapA = s.At(utA), snapB = s.At(utB);
            double[][] places = { new[] { StubPlace.PadLatitudeDeg, StubPlace.PadLongitudeDeg }, new[] { 40.0, -74.56 } };
            var fails = new List<string>();
            foreach (double[] p in places)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                GfOrbitCoverExplore.Block blk = GfOrbitCoverExplore.Dump(s, cpuA, cpuB, snapA, snapB, lv, p[0], p[1], bn);
                FieldChainRead r = BlockChain(blk);
                double texel = 0.5 * Math.PI * S0MarchPoses.Place.RadiusM / r.N;
                Console.WriteLine("== lat " + F(p[0]) + " lon " + F(p[1]) + ": face " + blk.Face + ", " + F(blk.KmPerTexel) + " km per texel, dump " + F(watch.Elapsed.TotalSeconds)
                                  + " s; low cover mean " + F(blk.CuA.Select((c, i) => 1.0 - (1.0 - c) * (1.0 - blk.DeckA[i])).Average()));
                float keep = FieldChainRead.ReadKOverride;
                try
                {
                    foreach (float k in new[] { FieldChainRead.ReadK, 8f })
                    {
                        FieldChainRead.ReadKOverride = k;
                        r.SetFrame(S0MarchPoses.Place, 0f, 0f);
                        bool gate = k == FieldChainRead.ReadK;
                        // fine grid over the interior: 4 samples per L0 texel
                        int margin = 2 << 4, m = (bn - 2 * margin) * 4;
                        var cov = new double[5][];
                        var means = new double[5];
                        for (int l = 0; l <= 4; l++)
                        {
                            float wF = (float)(texel * Math.Pow(2.0, l) / k);
                            cov[l] = ReadGrid(r, blk, margin, m, wF);
                            means[l] = cov[l].Average();
                        }
                        double worst = 0;
                        for (int a = 0; a <= 4; a++)
                        for (int b = a + 1; b <= 4; b++)
                            worst = Math.Max(worst, Math.Abs(means[a] - means[b]) / Math.Max(1e-6, 0.5 * (means[a] + means[b])));
                        Console.WriteLine("  k " + F(k) + " (a) low cover mean per level 0..4: " + string.Join(" ", means.Select(F)) + "; largest relative difference "
                                          + F(worst) + (gate ? " (bar 0.02)" : ""));
                        if (gate && worst > 0.02) fails.Add("lat " + F(p[0]) + " (a) " + F(worst));
                        for (int l = 0; l < 4; l++)
                        {
                            double pxM = texel * Math.Pow(2.0, l + 0.5) / k, stepM = blk.KmPerTexel * 1000.0 / 4.0;
                            var line = new List<string>();
                            foreach (double iso in new[] { 0.2, 0.5, 0.8 })
                            {
                                int unmatched;
                                double[] sh = Shifts(cov[l], cov[l + 1], m, iso, stepM, pxM, out unmatched);
                                if (sh.Length < 20)
                                {
                                    line.Add("c " + F(iso) + " -");
                                    continue;
                                }
                                double p50 = sh[sh.Length / 2], p95 = sh[(int)(0.95 * (sh.Length - 1))], max = sh[sh.Length - 1];
                                line.Add("c " + F(iso) + " p50/p95/max " + F(p50) + "/" + F(p95) + "/" + F(max) + " (" + sh.Length + ", unmatched " + unmatched + ")");
                                // GF-ORBIT2 check F2: D-GF-58's bar on the dump, median move <= 1 px at ReadK per level change and iso
                                // value (p95 reported); the comparison with k 8 held by construction (pure levels, only the pixel differs)
                                if (gate && !(p50 <= 1.0))
                                    fails.Add("lat " + F(p[0]) + " (b) level " + l + " c " + F(iso) + " median " + F(p50) + " px > 1 (p95 " + F(p95) + ")");
                            }
                            Console.WriteLine("  k " + F(k) + " (b) level " + l + " -> " + (l + 1) + " (px " + F(pxM / 1000.0) + " km) edge shift px: " + string.Join("; ", line));
                        }
                    }
                }
                finally
                {
                    FieldChainRead.ReadKOverride = keep;
                }
            }
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }

        // A's 1 px bar on an isolated weather-scale edge (check F5 (b), its estimate <= 0.3 px): a tanh ramp of the dump's median edge width
        // (G: 0.8 / |grad c| 37 - 56 km; 10-90 % width 48 km) along a great circle through the pad, 30 deg to the face's rows, Cu only, on the
        // L0Cube.N chain; the iso-lines c 0.2 / 0.5 / 0.8 between the partner levels l, l + 1 (0 .. 3) at ReadK, crossings along the rows
        // (x cos 30 deg: the normal move), in pixels of the footprint at lambda l + 0.5; every move <= 1 px.
        [TestMethod]
        public void AWeatherEdgeMovesAtMostOnePixelAtALevelChange()
        {
            const double WidthKm = 48.0, AngleDeg = 30.0;
            double a = WidthKm / (2.0 * 1.0986122886681098);
            int face, row, col;
            L0Cube.Split(L0Cube.TexelAt(StubPlace.PadLatitudeDeg, StubPlace.PadLongitudeDeg), out face, out row, out col);
            double px0, py0, pz0, px1, py1, pz1, px2, py2, pz2;
            L0Cube.Direction(L0Cube.Index(face, row, col), out px0, out py0, out pz0);
            L0Cube.Direction(L0Cube.Index(face, row, col + 1), out px1, out py1, out pz1);
            L0Cube.Direction(L0Cube.Index(face, row + 1, col), out px2, out py2, out pz2);
            double ca = Math.Cos(AngleDeg * Math.PI / 180.0), sa = Math.Sin(AngleDeg * Math.PI / 180.0);
            double[] t1 = Unit(px1 - px0, py1 - py0, pz1 - pz0), t2 = Unit(px2 - px0, py2 - py0, pz2 - pz0);
            double[] nrm = Unit(ca * t1[0] + sa * t2[0], ca * t1[1] + sa * t2[1], ca * t1[2] + sa * t2[2]);
            double rKm = S0MarchPoses.Place.RadiusM / 1000.0;
            FieldChainRead r = FieldChainRead.FromFunction(L0Cube.N, (x, y, z, c, h) =>
            {
                double d = rKm * Math.Asin(Math.Max(-1.0, Math.Min(1.0, x * nrm[0] + y * nrm[1] + z * nrm[2])));
                c[0] = 0.5 * (1.0 + Math.Tanh(d / a));
            });
            const int bn = 256;
            var blk = new GfOrbitCoverExplore.Block
            {
                Face = face, N = bn, Row0 = Math.Max(0, Math.Min(L0Cube.N - bn, row - bn / 2)), Col0 = Math.Max(0, Math.Min(L0Cube.N - bn, col - bn / 2)),
                KmPerTexel = rKm * Math.Sqrt((px1 - px0) * (px1 - px0) + (py1 - py0) * (py1 - py0) + (pz1 - pz0) * (pz1 - pz0)),
            };
            double texel = 0.5 * Math.PI * S0MarchPoses.Place.RadiusM / r.N;
            float keep = FieldChainRead.ReadKOverride;
            double worst = 0;
            try
            {
                foreach (float k in new[] { FieldChainRead.ReadK, 8f })
                {
                    FieldChainRead.ReadKOverride = k;
                    r.SetFrame(S0MarchPoses.Place, 0f, 0f);
                    int margin = 2 << 4, m = (bn - 2 * margin) * 4;
                    var cov = new double[5][];
                    for (int l = 0; l <= 4; l++) cov[l] = ReadGrid(r, blk, margin, m, (float)(texel * Math.Pow(2.0, l) / k));
                    for (int l = 0; l < 4; l++)
                    {
                        double pxM = texel * Math.Pow(2.0, l + 0.5) / k, stepM = blk.KmPerTexel * 1000.0 / 4.0;
                        var line = new List<string>();
                        foreach (double iso in new[] { 0.2, 0.5, 0.8 })
                        {
                            int unmatched;
                            double[] sh = Shifts(cov[l], cov[l + 1], m, iso, stepM, pxM, out unmatched, 1);
                            // a crossing at the grid's last sample can lose its partner: at most 1 %
                            Assert.IsTrue(sh.Length > 50 && unmatched <= sh.Length / 100, "the edge crosses the rows: " + sh.Length + " matched, " + unmatched + " unmatched");
                            double max = sh[sh.Length - 1] * ca;
                            line.Add("c " + F(iso) + " max " + F(max));
                            if (k == FieldChainRead.ReadK) worst = Math.Max(worst, max);
                        }
                        Console.WriteLine("k " + F(k) + " level " + l + " -> " + (l + 1) + " (px " + F(pxM / 1000.0) + " km): normal move px " + string.Join("; ", line));
                    }
                }
            }
            finally
            {
                FieldChainRead.ReadKOverride = keep;
            }
            Assert.IsTrue(worst <= 1.0, "a weather edge moves " + F(worst) + " px at a level change (bar 1)");
        }

        private static double[] Unit(double x, double y, double z)
        {
            double l = Math.Sqrt(x * x + y * y + z * z);
            return new[] { x / l, y / l, z / l };
        }

        // the block's regime-A Cu / deck on its face of an L0Cube.N chain (0 elsewhere), mips built; asserts the cube frames agree
        private static FieldChainRead BlockChain(GfOrbitCoverExplore.Block blk)
        {
            int bn = blk.N;
            FieldChainRead r = FieldChainRead.FromFunction(L0Cube.N, (x, y, z, c, h) =>
            {
                double lat = Math.Asin(Math.Max(-1.0, Math.Min(1.0, y))) * 180.0 / Math.PI, lon = Math.Atan2(z, x) * 180.0 / Math.PI;
                int face, row, col;
                L0Cube.Split(L0Cube.TexelAt(lat, lon), out face, out row, out col);
                int i = col - blk.Col0, j = row - blk.Row0;
                if (face != blk.Face || i < 0 || j < 0 || i >= bn || j >= bn) return;
                c[0] = blk.CuA[j * bn + i];
                c[1] = blk.DeckA[j * bn + i];
            });
            // the frames agree: the chain's level-0 texel at (Col0 + Gutter + i, Row0 + Gutter + j) holds the block's (i, j)
            int s0 = r.Side(0);
            for (int q = 0; q < 50; q++)
            {
                int i = (q * 37) % bn, j = (q * 53) % bn;
                int at = ((blk.Face * s0 + blk.Row0 + FieldChainBake.Gutter + j) * s0 + blk.Col0 + FieldChainBake.Gutter + i) * 4;
                Assert.AreEqual(blk.CuA[j * bn + i], HalfPrecision.FromBits(r.Cover[0][at]), 1e-3, "frame check texel " + i + ", " + j);
            }
            return r;
        }

        // the twin's low cover on an m^2 grid of 4 samples per L0 texel over the block's interior
        private static double[] ReadGrid(FieldChainRead r, GfOrbitCoverExplore.Block blk, int margin, int m, float wF)
        {
            var o = new double[m * m];
            float size = FieldChainBake.Size(r.N);
            System.Threading.Tasks.Parallel.For(0, m, () => new float[4], (j, ls, out4) =>
            {
                for (int i = 0; i < m; i++)
                {
                    float u = (FieldChainBake.Gutter + blk.Col0 + margin + (i + 0.5f) / 4f) / size;
                    float v = (FieldChainBake.Gutter + blk.Row0 + margin + (j + 0.5f) / 4f) / size;
                    r.SampleUv(blk.Face, u, v, wF, out4);
                    o[j * m + i] = 1.0 - (1.0 - out4[0]) * (1.0 - out4[1]);
                }
                return out4;
            }, out4 => { });
            return o;
        }

        // the iso-line moves (px) from field a to field b, Fs7FieldTests.EdgeMoves' estimator on the grid: along every row and every column
        // the crossings of iso (linear between samples) in a, each matched to the nearest crossing of b on the same line within 8 px
        // (unmatched counted: an edge that exists at one level only), sorted
        private static double[] Shifts(double[] a, double[] b, int m, double iso, double stepM, double pxM, out int unmatched, int axes = 2)
        {
            var o = new List<double>();
            unmatched = 0;
            var ca = new List<double>();
            var cb = new List<double>();
            for (int axis = 0; axis < axes; axis++)
            for (int line = 0; line < m; line++)
            {
                Crossings(a, m, axis, line, iso, ca);
                Crossings(b, m, axis, line, iso, cb);
                foreach (double e in ca)
                {
                    double best = double.MaxValue;
                    foreach (double g in cb) best = Math.Min(best, Math.Abs(g - e));
                    double px = best * stepM / pxM;
                    if (px <= 8.0) o.Add(px);
                    else unmatched++;
                }
            }
            o.Sort();
            return o.ToArray();
        }

        // the crossings of iso along row (axis 0) or column (axis 1) line, in samples
        private static void Crossings(double[] v, int m, int axis, int line, double iso, List<double> o)
        {
            o.Clear();
            for (int i = 0; i + 1 < m; i++)
            {
                double p = axis == 0 ? v[line * m + i] : v[i * m + line], q = axis == 0 ? v[line * m + i + 1] : v[(i + 1) * m + line];
                if ((p - iso) * (q - iso) < 0.0) o.Add(i + (iso - p) / (q - p));
            }
        }
    }
}
