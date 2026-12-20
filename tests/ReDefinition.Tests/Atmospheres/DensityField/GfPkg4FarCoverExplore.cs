using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.DensityField.I1Input;
using ReDefinition.Atmospheres.DensityField.Terrain;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.BodyParameters;
using ReDefinition.Tests.Atmospheres.MoistureTests;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // GF-PKG-4 item 1 CAUSE EXPLORE (no bar; numbers for the cause): k20b 20261219-062040 V8 at 5 000 km realises .169 of a drawable .416,
    // the march's own lattice .205, the fine step rule .277. The nadir column twin (GfPkg3ReconstructionExplore) realises the cover. This
    // marches the V8 PIXELS on the CPU twin (FieldRayMarch.Pixel: the product loop with the shell, the segments, the footprint w = theta t,
    // the product step rule at Medium, the shell-wide bound of the coarse level) from 5 000 km above the stub place, 1920 x 1080, fov 60,
    // over the disc's pixels (0.98 of its radius), uniform forced covers; rows by the disc's radius (four rings of equal width).
    // Result (2026-12-19): the flat field realises MORE than the vertical cover over the disc (Cu .3: .65, by radius .34 / .51 / .66 / .74;
    // the slant rays see the field's sides), so the march model loses nothing. Over the vertical map (ExploreV8PixelsOverTheVerticalMap)
    // the shell-wide bound at the FLAT top cut every lifted segment: Cu .4 realised .472 against .607 with the region's sphere, Sc .6 .556
    // against .666, queries per ray 4.9 against 15.1; the bound at the lifted top (WidenToShell's liftM) gives the region sphere's .607 /
    // .666 exactly.
    [TestClass]
    public class GfPkg4FarCoverExplore
    {
        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        [TestMethod]
        [TestCategory("Explore")]
        public void ExploreV8PixelsOnTheTwin()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            PlaceFrame place = FieldHostFrame.PlaceOn(StubPlace.HomeRadiusM);
            double r = place.RadiusM, alt = 5.0e6;
            var cam = new MarchCamera(place.Up * (r + alt), place.Up * -1.0, place.North, 60.0, 1920, 1080);
            OccupiedRegion region = FieldHostFrame.RegionOf(f, place, f.GroundM);
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium);
            MarchConstants k = MarchConstants.Build(cam, 1080, place, region, s, f.OverlapLengthM, 0);
            k.WidenToShell(cam.Position);
            f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
            Console.WriteLine("footprint at 5 000 km " + F(FieldRayMarch.Footprint(k, (float)alt)) + " m; shell " + F(k.ShellR[0] - k.ShellR[2]) + " .. "
                              + F(k.ShellR[1] - k.ShellR[2]) + " m; h_cell " + F(k.Step[2]));
            double ang = Math.Asin(r / (r + alt));
            double rPx = Math.Tan(ang) / cam.TanY * 0.5 * cam.Height * 0.98;
            float[] before = f.ForcedCover;
            bool mapBefore = f.UseCoverMap;
            try
            {
                f.UseCoverMap = false;
                float[][] cases = { new[] { 0.3f, 0f }, new[] { 0.6f, 0f }, new[] { 0f, 0.3f }, new[] { 0f, 0.6f }, new[] { 0.3f, 0.6f } };
                foreach (float[] cov in cases)
                {
                    f.ForcedCover = (float[])cov.Clone();
                    var rng = new Random(17);
                    const int bins = 4;
                    var sum = new double[bins];
                    var cnt = new int[bins];
                    var rule = new FieldRayMarch.Rule();
                    var counts = new FieldRayMarch.Counts();
                    const int n = 600;
                    for (int i = 0; i < n; i++)
                    {
                        // a uniform point of the disc
                        double rho = rPx * Math.Sqrt(rng.NextDouble()), phi = 2.0 * Math.PI * rng.NextDouble();
                        float px = (float)(0.5 * cam.Width + rho * Math.Cos(phi) - 0.5), py = (float)(0.5 * cam.Height + rho * Math.Sin(phi) - 0.5);
                        float xi = (float)rng.NextDouble();
                        float a = FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, rule, counts);
                        int b = Math.Min(bins - 1, (int)(bins * rho / rPx));
                        sum[b] += a;
                        cnt[b]++;
                    }
                    double all = 0.0;
                    for (int b = 0; b < bins; b++) all += sum[b];
                    double union = 1.0 - (1.0 - cov[0]) * (1.0 - cov[1]);
                    var line = new System.Text.StringBuilder("Cu " + F(cov[0]) + " Sc " + F(cov[1]) + " (union " + F(union) + "): disc " + F(all / n)
                                                                + " (" + F(all / n / union) + "), queries/ray " + F(counts.Samples / (double)n)
                                                                + ", cap hits " + counts.CapHits + "; by disc radius:");
                    for (int b = 0; b < bins; b++) line.Append(" " + F(cnt[b] > 0 ? sum[b] / cnt[b] : double.NaN));
                    Console.WriteLine(line.ToString());
                }
            }
            finally
            {
                f.ForcedCover = before;
                f.UseCoverMap = mapBefore;
                f.ClearFootSlope = 0f;
            }
        }

        // GPF-1: ExploreV8PixelsOverTheVerticalMap (the V8 pixels over the reader's CPU map and vertical map with the lift tiles) retired
        // with FieldI1Reader.Build and the lift tiles
    }
}
