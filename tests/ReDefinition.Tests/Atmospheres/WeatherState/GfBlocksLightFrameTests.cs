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
        //     slices (level-0 frame before: p90 c3 / c4 / c5 ~15 / 145 / 320 m at 8.3 m slices).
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
                    float read = v.StoredFrameZ(c, qx, qy, tq), first = v.FrameZ(qx, qy, tq, v.FillFootM(c, qx, qy));
                    float lay = v.FrameZ(cx, cy, tc, v.FillFootM(c, cx, cy));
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

        // the real height of type 0's top at chart (x, y) read at footprint wS
        private static float Top(FieldChainRead w, FieldTerrainChain g, float x, float y, float wS, float topM, float hb, float[] c4)
        {
            float he, dl;
            g.Sample(w, x, y, wS, out he, out dl);
            w.Sample(x, y, wS, c4);
            return TerrainTransform.Forward(topM + c4[2], he, dl, hb);
        }
    }
}
