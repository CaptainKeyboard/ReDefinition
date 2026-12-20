using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.WeatherState
{
    // GF-BLOCKS (k20b 20261220-180602 gf4.map_300km: grey blocks with stepped hard edges over land in the far level): the light volume's
    // coarse cascades lay a column in the frame at its voxel centre and every read between voxels takes the frame at its own point. For a
    // cloud top flat in the frame the read's slice must be the one its column was laid for: over the game's terrain chain (the home raster)
    // and the chain weather, per cascade 3 - 5 the frame height of the far cloud top at a read point q (FieldLightVolume.FrameZ at the
    // cascade's fill footprint, as ReadStored) against the same at the voxel centre (as VoxelCentre / the fill). Before the fix (level-0
    // frame) p90 over land 49 / 140 / 587 m at 8.3 m slices; the bar: p90 within 2 slices.
    [TestClass]
    public class GfBlocksLightFrameTests
    {
        private static string F(double v) { return v.ToString("0.000", CultureInfo.InvariantCulture); }

        [TestMethod]
        public void ACoarseCascadeReadsTheFrameItsColumnWasLaidIn()
        {
            FieldTerrainChain g;
            FieldTerrainChain.LiftParams p;
            DensityFieldSlice f = GpfLiftMarchCountTests.BuildField(out g, out p);
            FieldChainRead w = f.Weather;
            w.Ground = g;
            float zb, zt;
            FieldLightVolume.ShellRange(f, out zb, out zt);
            var v = new FieldLightVolume(0f, 0f, zb, zt, 0.3f, 0.3f, 0.9f) { Vertical = f.Vertical };
            float hb = f.Vertical.BlendDepthM, topM = f.Types[0].TopM, dz = v.DzM;
            var c4 = new float[4];
            var rng = new Random(11);
            var fails = new List<string>();
            for (int c = 3; c < FieldLightVolume.Cascades; c++)
            {
                float vox = FieldLightVolume.VoxelOf(c), ext = FieldLightVolume.GridN * vox;
                var eOld = new List<float>();
                var eNew = new List<float>();
                for (int i = 0; i < 40000 && eNew.Count < 2000; i++)
                {
                    // read points inside the cascade's window, at least a voxel from its rim
                    float qx = v.OriginX[c] + vox + (float)rng.NextDouble() * (ext - 2f * vox), qy = v.OriginY[c] + vox + (float)rng.NextDouble() * (ext - 2f * vox);
                    float he, dl;
                    g.Sample(w, qx, qy, 0f, out he, out dl);
                    if (dl == 0f && he <= 0f) continue;
                    int vi = (int)Math.Floor((qx - v.OriginX[c]) / vox), vj = (int)Math.Floor((qy - v.OriginY[c]) / vox);
                    float cx, cy, cz;
                    v.VoxelCentre(c, vi, vj, 0, out cx, out cy, out cz);
                    // the far sample's cloud top (its read at the voxel's footprint) at q and at the centre
                    float tq = Top(w, g, qx, qy, vox, topM, hb, c4), tc = Top(w, g, cx, cy, vox, topM, hb, c4);
                    eOld.Add(Math.Abs(v.FrameZ(qx, qy, tq) - v.FrameZ(cx, cy, tc)));
                    eNew.Add(Math.Abs(v.FrameZ(qx, qy, tq, v.FillFootM(c, qx, qy)) - v.FrameZ(cx, cy, tc, v.FillFootM(c, cx, cy))));
                }
                eOld.Sort();
                eNew.Sort();
                int n = eNew.Count;
                float p90Old = eOld[n * 9 / 10], p90New = eNew[n * 9 / 10];
                Console.WriteLine("cascade " + c + " voxel " + F(vox) + " m, " + n + " land points, slice " + F(dz) + " m: |frame error| p50 / p90 level-0 frame "
                                  + F(eOld[n / 2]) + " / " + F(p90Old) + " m, fill-footprint frame " + F(eNew[n / 2]) + " / " + F(p90New) + " m");
                if (n < 500) fails.Add("cascade " + c + ": only " + n + " land points");
                else if (!(p90New <= 2f * dz)) fails.Add("cascade " + c + ": p90 " + p90New + " m > 2 slices " + 2f * dz + " m");
            }
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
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
