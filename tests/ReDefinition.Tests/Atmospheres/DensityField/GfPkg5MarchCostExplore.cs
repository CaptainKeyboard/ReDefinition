using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // gf-pkg-5 item 4 CAUSE EXPLORE (no bar; numbers): k20b 20261219-083238 bg.flight_20km_overcast march 10.79 ms, bg.low_above_overcast
    // 10.18 ms. The product march on the CPU twin (FieldRayMarch.Pixel, Medium settings, T_min, clear skipping, the floor) at the S0 poses
    // flight_20km and low_above over a uniform deck (Sc .84 = the force's centre value; Sc .3 + Cu .3 for comparison): per ray the field
    // queries, the steps by kind, the share of rays that end at T_min (opacity >= 1 - T_min), the cap hits, and the queries per ray split
    // by the ray's final opacity (clear rays vs rays into the deck).
    [TestClass]
    public class GfPkg5MarchCostExplore
    {
        private static string F(double v)
        {
            return v.ToString("0.000", CultureInfo.InvariantCulture);
        }

        [TestMethod]
        [TestCategory("Explore")]
        public void ExploreOvercastMarchWork()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            PlaceFrame place = S0MarchPoses.Place;
            float[] before = f.ForcedCover;
            bool mapBefore = f.UseCoverMap;
            try
            {
                f.UseCoverMap = false;
                foreach (string pose in new[] { "flight_20km", "low_above" })
                foreach (float[] cov in new[] { new[] { 0f, 0.84f }, new[] { 0.3f, 0.3f } })
                {
                    f.ForcedCover = (float[])cov.Clone();
                    OccupiedRegion region = FieldHostFrame.RegionOf(f, place, f.GroundM);
                    MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium);
                    MarchCamera cam0 = FieldSlicePoses.Pose(pose, region.TopM);
                    var cam = new MarchCamera(cam0.Position, cam0.Forward, cam0.Up, S0MarchPoses.FovYDeg, 1920, 1080);
                    MarchConstants k = MarchConstants.Build(cam, 1080, place, region, s, f.OverlapLengthM, 0);
                    f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                    var rng = new Random(31);
                    var rule = new FieldRayMarch.Rule();
                    var all = new FieldRayMarch.Counts();
                    long qClear = 0, qCloud = 0, nClear = 0, nCloud = 0, nTmin = 0;
                    const int n = 1500;
                    for (int i = 0; i < n; i++)
                    {
                        var c = new FieldRayMarch.Counts();
                        float px = (float)(rng.NextDouble() * cam.Width), py = (float)(rng.NextDouble() * cam.Height);
                        float a = FieldRayMarch.Pixel(f, cam, place, k, px, py, (float)rng.NextDouble(), rule, c);
                        all.Add(c);
                        if (a >= 1f - s.TMin - 1e-4f) nTmin++;
                        if (a > 0.05f)
                        {
                            qCloud += c.Samples;
                            nCloud++;
                        }
                        else
                        {
                            qClear += c.Samples;
                            nClear++;
                        }
                    }
                    Console.WriteLine(pose + " Cu " + F(cov[0]) + " Sc " + F(cov[1]) + ": queries/ray " + F(all.Samples / (double)n) + " (clear rays "
                                      + F(nClear / (double)n) + " at " + F(qClear / Math.Max(1.0, nClear)) + ", cloudy rays at " + F(qCloud / Math.Max(1.0, nCloud))
                                      + "), steps/ray " + F(all.Steps / (double)n) + " of them floor " + F(all.FloorSteps / (double)n) + " skip "
                                      + F(all.SkipSteps / (double)n) + " cap " + F(all.CapSteps / (double)n) + ", requeries/ray " + F(all.Requeries / (double)n)
                                      + ", T_min reached " + F(nTmin / (double)n) + ", cap hits " + F(all.CapHits / (double)n) + ", N_max " + s.NMax
                                      + ", T_min " + F(s.TMin));
                }
            }
            finally
            {
                f.ForcedCover = before;
                f.UseCoverMap = mapBefore;
                f.ClearFootSlope = 0f;
            }
        }
    }
}
