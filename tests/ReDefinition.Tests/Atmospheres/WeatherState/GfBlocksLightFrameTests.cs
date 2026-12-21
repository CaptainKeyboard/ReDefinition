using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.WeatherState
{
    // GF-BLOCKS (D-GF-51; k20b 20261220-180602 gf4.map_300km: grey blocks with stepped hard edges over land in the far level): the light
    // volume's coarse cascades laid a column in the level-0 frame at its voxel centre and every read between voxels took the level-0 frame
    // at its own point. Now each column of c3 - c5 is laid in the frame at its cascade's fill footprint, the fill stores that frame at
    // FrameRes x FrameRes points a column, and a read blends the stored samples bilinearly (FieldLightVolume.FrameSample / StoredFrameZ;
    // GPU _FsLvFrame, FieldLvStoredZ); c0 - c2 stay in the level-0 frame. Over the game's terrain chain (the home raster) and the chain
    // weather.
    [TestClass]
    public class GfBlocksLightFrameTests
    {
        private static string F(double v) { return v.ToString("0.000", CultureInfo.InvariantCulture); }

        private static FieldLightVolume Volume(out DensityFieldSlice f, out FieldTerrainChain g)
        {
            FieldTerrainChain.LiftParams p;
            f = GpfLiftMarchCountTests.BuildField(out g, out p);
            f.Weather.Ground = g;
            float zb, zt;
            FieldLightVolume.ShellRange(f, out zb, out zt);
            return new FieldLightVolume(0f, 0f, zb, zt, 0.3f, 0.3f, 0.9f) { Vertical = f.Vertical };
        }

        // For a cloud top flat in the frame the read's slice must be the one its column was laid for. Per coarse cascade, at land read points
        // q, the frame height of the far cloud top at q (its read at the voxel's footprint) as the stored read maps it, against
        // (A) the frame at q itself at the fill footprint (the first fix's read, which removed the blocks in k20b 20261220-203639 at ~0.4 ms):
        //     bar p90 within 1 slice;
        // (B) the same top in the frame of the voxel centre q lies in (the gf-blocks test's measure, as the fill lays it): bar p90 within 2
        //     slices (level-0 frame before: p90 c3 / c4 / c5 50 / 147 / 273 - 587 m at 8.3 m slices, D-GF-48 (1); the line "before" this
        //     test prints is that measure on this raster).
        // The references (A) and (B) are the fill's frames: under DensityFieldSlice.FillQuery (lambda_8, D-GF-58 F1; GF-ORBIT2 check F1).
        [TestMethod]
        public void ACascadeReadsTheFrameItsColumnsWereLaidIn()
        {
            DensityFieldSlice f;
            FieldTerrainChain g;
            FieldLightVolume v = Volume(out f, out g);
            FieldChainRead w = f.Weather;
            float hb = f.Vertical.BlendDepthM, topM = f.Types[0].TopM, dz = v.DzM;
            var c4 = new float[4];
            var rng = new Random(11);
            var fails = new List<string>();
            for (int c = 3; c < FieldLightVolume.Cascades; c++)
            {
                float vox = FieldLightVolume.VoxelOf(c), ext = FieldLightVolume.GridN * vox;
                var eOld = new List<float>();
                var eA = new List<float>();
                var eB = new List<float>();
                var eFirstB = new List<float>();
                for (int i = 0; i < 40000 && eA.Count < 1500; i++)
                {
                    // read points inside the cascade's window, at least a voxel from its rim
                    float qx = v.OriginX[c] + vox + (float)rng.NextDouble() * (ext - 2f * vox), qy = v.OriginY[c] + vox + (float)rng.NextDouble() * (ext - 2f * vox);
                    float he, dl;
                    g.Sample(w, qx, qy, 0f, out he, out dl);
                    if (dl == 0f && he <= 0f) continue;
                    int vi = (int)Math.Floor((qx - v.OriginX[c]) / vox), vj = (int)Math.Floor((qy - v.OriginY[c]) / vox);
                    float cx, cy, cz;
                    v.VoxelCentre(c, vi, vj, 0, out cx, out cy, out cz);
                    float tq = Top(w, g, qx, qy, vox, topM, hb, c4), tc = Top(w, g, cx, cy, vox, topM, hb, c4);
                    float read = v.StoredFrameZ(c, qx, qy, tq), first = FillFrameZ(v, qx, qy, tq, v.FillFootM(c, qx, qy));
                    float lay = FillFrameZ(v, cx, cy, tc, v.FillFootM(c, cx, cy));
                    eOld.Add(Math.Abs(v.FrameZ(qx, qy, tq) - v.FrameZ(cx, cy, tc)));
                    eA.Add(Math.Abs(read - first));
                    eB.Add(Math.Abs(read - lay));
                    eFirstB.Add(Math.Abs(first - lay));
                }
                eOld.Sort();
                eA.Sort();
                eB.Sort();
                eFirstB.Sort();
                int n = eA.Count;
                float p90A = n > 0 ? eA[n * 9 / 10] : float.NaN, p90B = n > 0 ? eB[n * 9 / 10] : float.NaN;
                if (n > 0)
                    Console.WriteLine("cascade " + c + " voxel " + F(vox) + " m, " + n + " land points, slice " + F(dz) + " m, FrameRes " + FieldLightVolume.FrameRes
                                      + ": p50 / p90 (A) stored read vs the frame at q " + F(eA[n / 2]) + " / " + F(p90A) + " m; (B) vs the voxel centre's lay "
                                      + F(eB[n / 2]) + " / " + F(p90B) + " m (the first fix's read there " + F(eFirstB[n / 2]) + " / "
                                      + F(eFirstB[n * 9 / 10]) + " m); level-0 frame at q vs at the centre (before) " + F(eOld[n / 2]) + " / "
                                      + F(eOld[n * 9 / 10]) + " m");
                if (n < 500) fails.Add("cascade " + c + ": only " + n + " land points");
                else
                {
                    if (!(p90A <= dz)) fails.Add("cascade " + c + ": (A) p90 " + p90A + " m > 1 slice " + dz + " m");
                    if (!(p90B <= 2f * dz)) fails.Add("cascade " + c + ": (B) p90 " + p90B + " m > 2 slices " + 2f * dz + " m");
                }
            }
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }

        // The fill and the read share one frame: a read at a column's centre maps the voxel centre's real height (VoxelCentre, the fill's lay
        // in the frame at the centre) back onto its own slice, in every cascade, over land: p90 within a quarter slice (at an odd FrameRes the
        // middle sample is the centre: measured p90 0, max 0.04 m at FrameRes 3).
        [TestMethod]
        public void AReadAtAColumnCentreLandsOnTheSliceItWasLaidFor()
        {
            DensityFieldSlice f;
            FieldTerrainChain g;
            FieldLightVolume v = Volume(out f, out g);
            var rng = new Random(5);
            float hb = Math.Max(f.Vertical.BlendDepthM, 1f);
            var e = new List<float>();
            int land = 0, skipped = 0;
            for (int c = 0; c < FieldLightVolume.Cascades; c++)
            for (int t = 0; t < 300; t++)
            {
                int i = 1 + rng.Next(FieldLightVolume.GridN - 2), j = 1 + rng.Next(FieldLightVolume.GridN - 2), k = rng.Next(FieldLightVolume.GridNz);
                float x, y, z, h, d, o;
                v.VoxelCentre(c, i, j, k, out x, out y, out z);
                v.ColumnFrame(c, i, j, out h, out d, out o);
                // the terrain transform is invertible only where 1 - Delta / H_b > 0 and in air (TerrainTransform.Inverse; the frame's own
                // domain, before this change as after it)
                if (!(1f - d / hb > 0f) || TerrainTransform.Rock(z, h, d))
                {
                    skipped++;
                    continue;
                }
                if (d != 0f) land++;
                e.Add(Math.Abs(v.ReadFrameZ(c, x, y, z) - (v.ZBaseM + (k + 0.5f) * v.DzM)));
            }
            e.Sort();
            int n = e.Count;
            Console.WriteLine("|z_v(read at the centre) - slice centre| p50 / p90 / max " + F(e[n / 2]) + " / " + F(e[n * 9 / 10]) + " / " + F(e[n - 1])
                              + " m over " + n + " voxels (" + land + " over land; " + skipped + " outside the transform's domain), slice " + F(v.DzM) + " m");
            Assert.IsTrue(land > 100, "too few land columns: " + land);
            Assert.IsTrue(e[n * 9 / 10] <= 0.25f * v.DzM, "a read at a column centre is p90 " + e[n * 9 / 10] + " m off its slice");
        }

        // blocks2 check F4: THE FADE-BAND REUSE (FieldLightVolume.PairFrameZ; GPU FieldLvRead): where c0 >= StoredFrameFrom and c0 + 1 fill at
        // one footprint at q (c0's window outside c0 - 1's handover band), the read of c0 + 1 takes c0's stored frame. At land points where
        // the reuse is taken, against the truth (the fill's frame at q at that footprint, the (A) measure): p90 within 1 slice, and no worse
        // than c0 + 1's own stored read (whose samples are 4x sparser; the check's analytic claim). Printed, not gated: the distance to c0 + 1's
        // own read and to c0 + 1's voxel-centre lay. The (B) bar does not apply here: in the fade band c0 + 1 lays its columns at c0's finer
        // footprint, so its frame varies within its own voxel and its own read is as far from its centre's lay as the reuse is.
        [TestMethod]
        public void TheFadeBandReuseOfTheFinerCascadesFrameHoldsTheCoarserLay()
        {
            DensityFieldSlice f;
            FieldTerrainChain g;
            FieldLightVolume v = Volume(out f, out g);
            FieldChainRead w = f.Weather;
            float hb = f.Vertical.BlendDepthM, topM = f.Types[0].TopM, dz = v.DzM;
            var c4 = new float[4];
            var rng = new Random(17);
            var fails = new List<string>();
            for (int c0 = FieldLightVolume.StoredFrameFrom; c0 + 1 < FieldLightVolume.Cascades; c0++)
            {
                int c1 = c0 + 1;
                float vox0 = FieldLightVolume.VoxelOf(c0), ext0 = FieldLightVolume.GridN * vox0, vox1 = FieldLightVolume.VoxelOf(c1);
                var eS = new List<float>();
                var eL = new List<float>();
                var eT = new List<float>();
                var eOwnT = new List<float>();
                var eOwnL = new List<float>();
                int notReused = 0;
                for (int i = 0; i < 60000 && eS.Count < 1500; i++)
                {
                    float qx = v.OriginX[c0] + vox0 + (float)rng.NextDouble() * (ext0 - 2f * vox0);
                    float qy = v.OriginY[c0] + vox0 + (float)rng.NextDouble() * (ext0 - 2f * vox0);
                    float f0 = v.FillFootM(c0, qx, qy), f1 = v.FillFootM(c1, qx, qy);
                    if (!(Math.Abs(f1 - f0) <= 1e-3f * f1)) continue;
                    float he, dl;
                    g.Sample(w, qx, qy, 0f, out he, out dl);
                    if (dl == 0f && he <= 0f) continue;
                    float tq = Top(w, g, qx, qy, vox1, topM, hb, c4);
                    float zA, zB;
                    v.PairFrameZ(c0, true, qx, qy, tq, out zA, out zB);
                    if (zB != zA) notReused++;
                    int vi = (int)Math.Floor((qx - v.OriginX[c1]) / vox1), vj = (int)Math.Floor((qy - v.OriginY[c1]) / vox1);
                    float cx, cy, cz;
                    v.VoxelCentre(c1, vi, vj, 0, out cx, out cy, out cz);
                    float tc = Top(w, g, cx, cy, vox1, topM, hb, c4);
                    float own = v.StoredFrameZ(c1, qx, qy, tq), truth = FillFrameZ(v, qx, qy, tq, f1);
                    float lay = FillFrameZ(v, cx, cy, tc, v.FillFootM(c1, cx, cy));
                    eS.Add(Math.Abs(zB - own));
                    eL.Add(Math.Abs(zB - lay));
                    eT.Add(Math.Abs(zB - truth));
                    eOwnT.Add(Math.Abs(own - truth));
                    eOwnL.Add(Math.Abs(own - lay));
                }
                eS.Sort();
                eL.Sort();
                eT.Sort();
                eOwnT.Sort();
                eOwnL.Sort();
                int n = eS.Count;
                if (n > 0)
                    Console.WriteLine("c0 " + c0 + ": " + n + " land points with the reuse (" + notReused + " not reused), slice " + F(dz)
                                      + " m: p50 / p90 reuse vs the truth " + F(eT[n / 2]) + " / " + F(eT[n * 9 / 10]) + " m (c0 + 1's own read "
                                      + F(eOwnT[n / 2]) + " / " + F(eOwnT[n * 9 / 10]) + " m); reuse vs c0 + 1's own read " + F(eS[n / 2]) + " / "
                                      + F(eS[n * 9 / 10]) + " m; vs c0 + 1's voxel-centre lay " + F(eL[n / 2]) + " / " + F(eL[n * 9 / 10])
                                      + " m (c0 + 1's own read " + F(eOwnL[n / 2]) + " / " + F(eOwnL[n * 9 / 10]) + " m)");
                if (n < 500) fails.Add("c0 " + c0 + ": only " + n + " reuse points");
                else
                {
                    if (notReused > 0) fails.Add("c0 " + c0 + ": " + notReused + " points with equal footprints did not reuse c0's frame");
                    if (!(eT[n * 9 / 10] <= dz)) fails.Add("c0 " + c0 + ": p90 vs the truth " + eT[n * 9 / 10] + " m > 1 slice");
                    if (!(eT[n * 9 / 10] <= eOwnT[n * 9 / 10])) fails.Add("c0 " + c0 + ": the reuse p90 " + eT[n * 9 / 10] + " m is worse than c0 + 1's own read " + eOwnT[n * 9 / 10] + " m");
                }
            }
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }

        // GF-ORBIT2 check F1 (D-GF-58 F1: the fill keeps lambda_8, its light is today's in every flight pose): the fill's lay frame
        // (ColumnFrame, VoxelCentre's z), its stored frames (FrameSample, StoredFrameZ) and the top / base of its marches (TopRealM / BaseRealM
        // at LayFootM, as DirectTau evaluates them under FillQuery) are bit for bit the same with the far read at ReadK and at k 8 (today), in
        // every cascade, for two lay centres. EXPECTATION BASELINE (must differ): the frame at the fill footprint read outside FillQuery (the
        // march's lambda) changes with k in the coarse cascades.
        [TestMethod]
        public void TheFillsFramesKeepTheK8Rule()
        {
            DensityFieldSlice f;
            FieldTerrainChain g;
            FieldLightVolume v0 = Volume(out f, out g);
            FieldChainRead w = f.Weather;
            float perM = w.LambdaPerM;
            Assert.IsTrue(w.LambdaPerM8 > perM, "the far read is finer than k 8 (ReadK " + FieldChainRead.ReadK + ")");
            var rng = new Random(23);
            int compared = 0, baselineDiffers = 0;
            try
            {
                foreach (float[] centre in new[] { new[] { 0f, 0f }, new[] { 61234f, -38211f } })
                {
                    var v = new FieldLightVolume(centre[0], centre[1], v0.ZBaseM, v0.ZTopM, 0.3f, 0.3f, 0.9f) { Vertical = f.Vertical };
                    for (int c = 0; c < FieldLightVolume.Cascades; c++)
                    for (int t = 0; t < 150; t++)
                    {
                        int i = rng.Next(FieldLightVolume.GridN), j = rng.Next(FieldLightVolume.GridN), k = rng.Next(FieldLightVolume.GridNz);
                        int m = rng.Next(FieldLightVolume.GridN * FieldLightVolume.FrameRes), n = rng.Next(FieldLightVolume.GridN * FieldLightVolume.FrameRes);
                        var vals = new float[2][];
                        var plain = new float[2];
                        for (int pass = 0; pass < 2; pass++)
                        {
                            w.LambdaPerM = pass == 0 ? w.LambdaPerM8 : perM;
                            float h, d, o, sh, sd, so, x, y, z;
                            v.ColumnFrame(c, i, j, out h, out d, out o);
                            v.VoxelCentre(c, i, j, k, out x, out y, out z);
                            float[] st = new float[3];
                            if (c >= FieldLightVolume.StoredFrameFrom) v.FrameSample(c, m, n, out st[0], out st[1], out st[2]);
                            sh = st[0];
                            sd = st[1];
                            so = st[2];
                            float lay = v.LayFootM(c, x, y), top, bas;
                            bool keep = DensityFieldSlice.FillQuery;
                            DensityFieldSlice.FillQuery = true;
                            try
                            {
                                top = v.TopRealM(x, y, lay);
                                bas = v.BaseRealM(x, y, lay);
                            }
                            finally
                            {
                                DensityFieldSlice.FillQuery = keep;
                            }
                            float read = c >= FieldLightVolume.StoredFrameFrom ? v.StoredFrameZ(c, x + 0.37f * FieldLightVolume.VoxelOf(c), y, z) : 0f;
                            vals[pass] = new[] { h, d, o, z, sh, sd, so, top, bas, read };
                            plain[pass] = v.FrameZ(x, y, z, v.FillFootM(c, x, y));
                        }
                        for (int q = 0; q < vals[0].Length; q++)
                            Assert.AreEqual(Bits(vals[0][q]), Bits(vals[1][q]),
                                "cascade " + c + " value " + q + " at (" + i + ", " + j + ", " + k + "): k 8 " + vals[0][q] + ", ReadK " + vals[1][q]);
                        if (Bits(plain[0]) != Bits(plain[1])) baselineDiffers++;
                        compared++;
                    }
                }
            }
            finally
            {
                w.LambdaPerM = perM;
            }
            Console.WriteLine(compared + " voxels bit-identical at ReadK and k 8 (lay frame, voxel z, stored frame sample and read, top, base); the frame"
                              + " outside FillQuery differs in " + baselineDiffers);
            Assert.IsTrue(baselineDiffers > 0, "expectation baseline: the march's frame at the fill footprint changes with k somewhere");
        }

        private static int Bits(float v) { return BitConverter.ToInt32(BitConverter.GetBytes(v), 0); }

        // the frame height at footprint footM as the fill reads it (lambda_8 under DensityFieldSlice.FillQuery, D-GF-58 F1)
        private static float FillFrameZ(FieldLightVolume v, float x, float y, float z, float footM)
        {
            bool keep = DensityFieldSlice.FillQuery;
            DensityFieldSlice.FillQuery = true;
            try
            {
                return v.FrameZ(x, y, z, footM);
            }
            finally
            {
                DensityFieldSlice.FillQuery = keep;
            }
        }

        // the real height of type 0's top at chart (x, y) read at footprint wS as the fill reads it (under FillQuery: lambda_8, D-GF-58 F1;
        // the volume's columns hold the fill's cloud)
        private static float Top(FieldChainRead w, FieldTerrainChain g, float x, float y, float wS, float topM, float hb, float[] c4)
        {
            bool keep = DensityFieldSlice.FillQuery;
            DensityFieldSlice.FillQuery = true;
            try
            {
                float he, dl;
                g.Sample(w, x, y, wS, out he, out dl);
                w.Sample(x, y, wS, c4);
                return TerrainTransform.Forward(topM + c4[2], he, dl, hb);
            }
            finally
            {
                DensityFieldSlice.FillQuery = keep;
            }
        }
    }
}
