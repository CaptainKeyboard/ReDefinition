using System;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.BodyParameters;
using ReDefinition.Tests.Atmospheres.DensityField;

namespace ReDefinition.Tests.Atmospheres.WeatherState
{
    // GF-BLOCKS CAUSE EXPLORE (no bar; numbers for the cause): k20b 20261220-180602 gf4.map_300km showed grey blocks with hard step edges in
    // the far level over land. The CPU twin of the product march (FieldRayMarch) at 300 km over the game's terrain chain and lift pass
    // (GpfLiftMarchCountTests' field) against the reference march along the same rays (Rule.NoSkip: no clear skip, the extended sphere's
    // whole chord); per pose the pixels whose alpha differs, the skip violations at 50 m, and both alpha images as PGM under
    // GF_BLOCKS_OUT (unset: no images).
    // Result (2026-12-20, 32 400 rays per pose, every 8th pixel of 1920 x 1080): nadir mean alpha .2505 / .2505, |d| > .05 at 4 pixels;
    // pitch 60 .1125 / .1125, 1 pixel; skip violations 0 of 17 358 / 19 810 checked skips: the march's skips, the lift walk and the chain
    // bound do NOT cut the far level (density candidates ruled out). The light frame (ExploreTheLightFrameErrorPerCascade): a far
    // sample's cloud top in the level-0 frame at q against the same at its voxel centre, over land, p50 / p90 / p99: c3 6.7 / 49 / 600 m,
    // c4 17 / 140 / 2 768 m, c5 61 / 587 / 9 795 m at 8.3 m slices; in the frame at the voxel's footprint c3 0 / 4.2 / 53 m, c4 0 / 5.2 /
    // 276 m, c5 0 / 10.6 / 304 m: the cause (fix FieldLightVolume.FrameZ at the fill footprint, GfBlocksLightFrameTests).
    [TestClass]
    public class GfBlocksExplore
    {
        private static string F(double v) { return v.ToString("0.0000", CultureInfo.InvariantCulture); }

        [TestMethod]
        [TestCategory("Explore")]
        public void ExploreTheFarLevelAgainstTheReferenceMarch()
        {
            FieldTerrainChain g;
            FieldTerrainChain.LiftParams p;
            DensityFieldSlice f = GpfLiftMarchCountTests.BuildField(out g, out p);
            PlaceFrame place = S0MarchPoses.Place;
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium);
            OccupiedRegion region = FieldHostFrame.RegionOf(f, place, f.GroundM);
            string outDir = Environment.GetEnvironmentVariable("GF_BLOCKS_OUT");
            int step = 8;
            foreach (double[] pose in new[] { new[] { 300000.0, 90.0 }, new[] { 300000.0, 60.0 } })
            {
                double alt = pose[0], pr = pose[1] * Math.PI / 180.0;
                Double3 fwd = place.North * Math.Cos(pr) - place.Up * Math.Sin(pr), up = place.North * Math.Sin(pr) + place.Up * Math.Cos(pr);
                var cam = new MarchCamera(place.Up * (place.RadiusM + alt), fwd, up, 60.0, 1920, 1080);
                MarchConstants k = MarchConstants.Build(cam, 1080, place, region, s, f.OverlapLengthM, 0);
                k.WidenToShell(cam.Position, g.LiftMaxM + FieldHostFrame.WideBoundMargin(cam.Position.Length, k.ShellR[0]));
                MarchConstants kr = MarchConstants.Build(cam, 1080, place, region, s, f.OverlapLengthM, 0);
                kr.WidenToShell(cam.Position, g.LiftMaxM + FieldHostFrame.WideBoundMargin(cam.Position.Length, kr.ShellR[0]));
                kr.Limits[0] = 4096f;
                int w = cam.Width / step, h = cam.Height / step;
                var a = new float[w * h];
                var r = new float[w * h];
                var c = new FieldRayMarch.Counts();
                var cr = new FieldRayMarch.Counts();
                int over05 = 0, over20 = 0, lower = 0;
                double sum = 0.0, sumR = 0.0;
                for (int j = 0; j < h; j++)
                for (int i = 0; i < w; i++)
                {
                    float px = i * step + 0.5f * step, py = j * step + 0.5f * step, xi = (float)((0.5 + 0.6180339887 * i + 0.7548776662 * j) % 1.0);
                    f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                    float x = FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, new FieldRayMarch.Rule { CheckSkipStepM = 50f }, c);
                    f.ClearFootSlope = FieldRayMarch.Footprint(kr, 1f);
                    float y = FieldRayMarch.Pixel(f, cam, place, kr, px, py, xi, new FieldRayMarch.Rule { NoSkip = true }, cr);
                    a[j * w + i] = x;
                    r[j * w + i] = y;
                    sum += x;
                    sumR += y;
                    float d = Math.Abs(x - y);
                    if (d > 0.05f) over05++;
                    if (d > 0.2f) over20++;
                    if (x < y - 0.05f) lower++;
                }
                f.ClearFootSlope = 0f;
                int n = w * h;
                Console.WriteLine("pose alt " + F(alt) + " pitch " + F(pose[1]) + ": " + n + " rays, mean alpha product " + F(sum / n) + " reference " + F(sumR / n)
                                  + "; |d| > .05: " + over05 + " (product lower: " + lower + "), > .2: " + over20 + "; skip checks " + c.SkipChecks
                                  + " violations " + c.SkipViolations + "; samples per ray " + F((double)c.Samples / n) + " / " + F((double)cr.Samples / n)
                                  + "; cap hits " + c.CapHits + " / " + cr.CapHits + "; lift max " + F(g.LiftMaxM));
                if (!string.IsNullOrEmpty(outDir))
                {
                    Directory.CreateDirectory(outDir);
                    string tag = "p" + ((int)pose[1]).ToString(CultureInfo.InvariantCulture);
                    Pgm(Path.Combine(outDir, tag + "-product.pgm"), a, w, h);
                    Pgm(Path.Combine(outDir, tag + "-reference.pgm"), r, w, h);
                }
            }
        }

        // The light volume's frame error: a far sample at q (footprint wS) reads the slice zv = frame(q, its cloud top) while the stored
        // column it interpolates was laid at the voxel centre c in frame(c); for a cloud flat in the frame the two agree. Per cascade voxel:
        // |frame(q, top(q)) - frame(c, top(c))| with the frame read at level 0 (today) and at the voxel's footprint, over land points.
        [TestMethod]
        [TestCategory("Explore")]
        public void ExploreTheLightFrameErrorPerCascade()
        {
            FieldTerrainChain g;
            FieldTerrainChain.LiftParams p;
            DensityFieldSlice f = GpfLiftMarchCountTests.BuildField(out g, out p);
            FieldChainRead w = f.Weather;
            float hb = f.Vertical.BlendDepthM, topM = f.Types[0].TopM;
            float zb, zt;
            FieldLightVolume.ShellRange(f, out zb, out zt);
            float dz = (zt - zb) / FieldLightVolume.GridNz;
            Console.WriteLine("H_b " + F(hb) + " m, Cu top " + F(topM) + " m, slice " + F(dz) + " m");
            var rng = new Random(11);
            var c4 = new float[4];
            for (int c = 2; c < FieldLightVolume.Cascades; c++)
            {
                float vox = FieldLightVolume.VoxelM0 * (float)Math.Pow(FieldLightVolume.CascadeRatio, c);
                float wS = Math.Max(vox, 500f);
                var e0 = new System.Collections.Generic.List<float>();
                var e1 = new System.Collections.Generic.List<float>();
                for (int i = 0; i < 40000 && e0.Count < 4000; i++)
                {
                    float qx = (float)((rng.NextDouble() * 2.0 - 1.0) * 600000.0), qy = (float)((rng.NextDouble() * 2.0 - 1.0) * 600000.0);
                    float cx = (float)((Math.Floor(qx / vox) + 0.5) * vox), cy = (float)((Math.Floor(qy / vox) + 0.5) * vox);
                    float he, dl;
                    g.Sample(w, qx, qy, 0f, out he, out dl);
                    if (dl == 0f && he <= 0f) continue;
                    float tq = Top(w, g, qx, qy, wS, topM, hb, c4), tc = Top(w, g, cx, cy, wS, topM, hb, c4);
                    e0.Add(Math.Abs(Frame(w, g, qx, qy, tq, 0f, hb, c4) - Frame(w, g, cx, cy, tc, 0f, hb, c4)));
                    e1.Add(Math.Abs(Frame(w, g, qx, qy, tq, vox, hb, c4) - Frame(w, g, cx, cy, tc, vox, hb, c4)));
                }
                e0.Sort();
                e1.Sort();
                int n = e0.Count;
                Console.WriteLine("cascade " + c + " voxel " + F(vox) + " m, " + n + " land points: |frame error| level 0 p50 " + F(e0[n / 2]) + " p90 " + F(e0[n * 9 / 10])
                                  + " p99 " + F(e0[n * 99 / 100]) + " m; at the voxel's footprint p50 " + F(e1[n / 2]) + " p90 " + F(e1[n * 9 / 10]) + " p99 " + F(e1[n * 99 / 100]) + " m");
            }
        }

        // the real height of type 0's top at chart (x, y) for footprint wS (the sample's read)
        private static float Top(FieldChainRead w, FieldTerrainChain g, float x, float y, float wS, float topM, float hb, float[] c4)
        {
            float he, dl;
            g.Sample(w, x, y, wS, out he, out dl);
            w.Sample(x, y, wS, c4);
            return TerrainTransform.Forward(topM + c4[2], he, dl, hb);
        }

        // the light volume's frame height of real z at (x, y), the chains read at footprint wFrame
        private static float Frame(FieldChainRead w, FieldTerrainChain g, float x, float y, float z, float wFrame, float hb, float[] c4)
        {
            float he, dl;
            g.Sample(w, x, y, wFrame, out he, out dl);
            w.Sample(x, y, wFrame, c4);
            float sum = c4[0] + c4[1];
            float off = sum > 0f ? (c4[0] * c4[2] + c4[1] * c4[3]) / sum : c4[2];
            return TerrainTransform.Inverse(z, he, dl, hb) - off;
        }

        private static void Pgm(string path, float[] v, int w, int h)
        {
            using (var s = new FileStream(path, FileMode.Create))
            {
                byte[] head = System.Text.Encoding.ASCII.GetBytes("P5\n" + w + " " + h + "\n255\n");
                s.Write(head, 0, head.Length);
                var b = new byte[w * h];
                for (int i = 0; i < b.Length; i++) b[i] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(255.0 * v[i])));
                s.Write(b, 0, b.Length);
            }
        }
    }
}
