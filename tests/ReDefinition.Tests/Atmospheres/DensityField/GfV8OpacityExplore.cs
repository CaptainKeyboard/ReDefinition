using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // GF-V8 CAUSE EXPLORE (no bar; numbers for the cause): k20b 20261220-115728 V8 inner ring realised .56 at drawable .43 (Cu .415,
    // deck .014). Per uniform forced cover: the near image (fine march at ThresholdLevelW0, the calibration's target), the nadir column's
    // far alpha at footprints across and beyond the threshold table's last level (2 048 m) to V8's, and the V8 pixels of the inner ring
    // (FieldHostFrame.DiscInnerShare) on the CPU twin of the product loop.
    // Result (2026-12-20, before the fix): the calibration holds (Cu .415: near image .419, nadir column .410 at every footprint 256 m ..
    // 10 km; nadir pixel .437), but the inner ring's pixels realise .548 against the fine march's .439 along the same rays, the excess
    // growing with the ring's radius (zenith up to ~20 deg): the slant far steps decorrelated over the far slab's chord (cause; fix
    // FieldRayMarch.HorizontalOverlapM). The twin's .551 (Cu + deck) matches the game's .562.
    [TestClass]
    public class GfV8OpacityExplore
    {
        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        // The near and middle views under the GF-V8 overlap change: the mean pixel alpha with the horizontal overlap over L_par alone (before)
        // and over max(L_par, w) (after), and the fine reference along the same rays (~1 m footprint, N_max 4096), per pose (altitude, pitch
        // below the horizon; V8: the inner ring), uniform Cu .415, the same pixels and xi.
        // Result (2026-12-20, Cu .415): before / after / fine 1.5 km .382 / .382 / .390; 3 km .510 / .510 / .513; 20 km pitch 45 .569 / .559 /
        // .570; 100 km pitch 60 .561 / .484 / .467; 300 km nadir .592 / .420 / .425; V8 inner ring .547 / .401 / .428. (L_par + w instead of
        // the max: 20 km .549, 100 km .461, 300 km .411; the slab chord over the slab's ray length instead of the step's: 20 km .544, 100 km
        // .494, 300 km .450, V8 .418 - both rejected.)
        [TestMethod]
        [TestCategory("Explore")]
        public void ExploreTheOverlapChangeAtNearPoses()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            PlaceFrame place = FieldHostFrame.PlaceOn(StubPlace.HomeRadiusM);
            OccupiedRegion region = FieldHostFrame.RegionOf(f, place, f.GroundM);
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium);
            float[] before = f.ForcedCover;
            bool mapBefore = f.UseCoverMap;
            try
            {
                f.UseCoverMap = false;
                f.ForcedCover = new[] { 0.415f, 0f };
                foreach (double[] pose in new[] { new[] { 1500.0, 10.0 }, new[] { 3000.0, 25.0 }, new[] { 20000.0, 45.0 }, new[] { 100000.0, 60.0 }, new[] { 300000.0, 90.0 }, new[] { 5.0e6, 90.0 } })
                {
                    double alt = pose[0], p = pose[1] * Math.PI / 180.0;
                    Double3 fwd = place.North * Math.Cos(p) - place.Up * Math.Sin(p), up = place.North * Math.Sin(p) + place.Up * Math.Cos(p);
                    var cam = new MarchCamera(place.Up * (place.RadiusM + alt), fwd, up, 60.0, 1920, 1080);
                    MarchConstants k = MarchConstants.Build(cam, 1080, place, region, s, f.OverlapLengthM, 0);
                    k.WidenToShell(cam.Position);
                    f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                    var oldRule = new FieldRayMarch.Rule { FootprintOverlap = false };
                    var newRule = new FieldRayMarch.Rule();
                    var c0 = new FieldRayMarch.Counts();
                    var c1 = new FieldRayMarch.Counts();
                    var rng = new Random(5);
                    // the fine reference along the same rays: footprint ~1 m at the pose's distance, N_max 4096
                    double scale = Math.Max(10.0, alt / 1000.0);
                    MarchConstants kf = MarchConstants.Build(cam, 1080 * scale, place, region, s, f.OverlapLengthM, 0);
                    kf.WidenToShell(cam.Position);
                    kf.Limits[0] = 4096f;
                    var cf = new FieldRayMarch.Counts();
                    double aF = 0.0;
                    double a0 = 0.0, a1 = 0.0, maxD = 0.0;
                    int hits = 0, n = 0, over01 = 0;
                    for (int i = 0; i < 1500; i++)
                    {
                        float px = (float)(rng.NextDouble() * cam.Width), py = (float)(rng.NextDouble() * cam.Height), xi = (float)rng.NextDouble();
                        if (alt > 1e6)
                        {
                            // V8: the inner ring (35 px of the disc's ~101 px radius)
                            double rho = 35.0 * Math.Sqrt(rng.NextDouble()), phi = 2.0 * Math.PI * rng.NextDouble();
                            px = (float)(0.5 * cam.Width + rho * Math.Cos(phi));
                            py = (float)(0.5 * cam.Height + rho * Math.Sin(phi));
                        }
                        float x0 = FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, oldRule, c0);
                        float x1 = FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, newRule, c1);
                        f.ClearFootSlope = FieldRayMarch.Footprint(kf, 1f);
                        aF += FieldRayMarch.Pixel(f, cam, place, kf, px, py, xi, newRule, cf);
                        f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                        n++;
                        if (Math.Max(x0, x1) > 0.001f) hits++;
                        a0 += x0;
                        a1 += x1;
                        maxD = Math.Max(maxD, Math.Abs(x1 - x0));
                        if (Math.Abs(x1 - x0) > 0.01) over01++;
                    }
                    Console.WriteLine("pose alt " + F(alt) + " m pitch " + F(pose[1]) + ": mean alpha before " + F(a0 / n) + " after " + F(a1 / n) + " fine reference " + F(aF / n)
                                      + " (fine cap hits " + cf.CapHits + ") (cloudy pixels " + hits + " of " + n + "), max |d| " + F(maxD) + ", pixels |d| > .01: " + over01 + "; footprint at 10 km " + F(FieldRayMarch.Footprint(k, 10000f)) + " m");
                }
            }
            finally
            {
                f.ForcedCover = before;
                f.UseCoverMap = mapBefore;
                f.ClearFootSlope = 0f;
            }
        }

        [TestMethod]
        [TestCategory("Explore")]
        public void ExploreV8InnerRingAgainstTheNearImage()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float shell = Math.Max(f.Types[0].TopM, f.Types[1].TopM) - Math.Min(f.Types[0].BaseM, f.Types[1].BaseM);
            // the calibration's rule (DensityFieldSlice.MarchRule over the product sheet of DensityFieldSliceTests.Field)
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, ScaleSheet.ProductVariant);
            var rule = new FieldColumnUnion.Rule
            {
                GlobalLvM = (float)CoverUnion.DecorrelationLengthM(sheet),
                HCellM = shell / 4f,
            };
            var fine = new FieldColumnUnion.Rule { GlobalLvM = rule.GlobalLvM, HCellM = rule.HCellM, NMax = DensityFieldSlice.ThresholdCalFineNMax };
            PlaceFrame place = FieldHostFrame.PlaceOn(StubPlace.HomeRadiusM);
            double r = place.RadiusM, alt = 5.0e6;
            var cam = new MarchCamera(place.Up * (r + alt), place.Up * -1.0, place.North, 60.0, 1920, 1080);
            OccupiedRegion region = FieldHostFrame.RegionOf(f, place, f.GroundM);
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium);
            MarchConstants k = MarchConstants.Build(cam, 1080, place, region, s, f.OverlapLengthM, 0);
            k.WidenToShell(cam.Position);
            float wV8 = FieldRayMarch.Footprint(k, (float)alt);
            Console.WriteLine("footprint at 5 000 km " + F(wV8) + " m; GlobalLv " + F(rule.GlobalLvM) + " h_cell " + F(rule.HCellM) + "; Cu threshold table rows 0/6/12: "
                              + F(f.Types[0].ThresholdCoverOf(0.4f, 0.5f)) + " " + F(f.Types[0].ThresholdCoverOf(0.4f, 32f)) + " " + F(f.Types[0].ThresholdCoverOf(0.4f, 2048f)));
            double ang = Math.Asin(r / (r + alt));
            double rPx = Math.Tan(ang) / cam.TanY * 0.5 * cam.Height;
            double rInner = FieldHostFrame.DiscInnerShare * rPx;
            float[] before = f.ForcedCover;
            bool mapBefore = f.UseCoverMap;
            try
            {
                f.UseCoverMap = false;
                float[][] cases = { new[] { 0.415f, 0.014f }, new[] { 0.2f, 0f }, new[] { 0f, 0.43f } };
                float[] ws = { 256f, 1024f, 2048f, 4096f, wV8, 10000f };
                foreach (float[] cov in cases)
                {
                    f.ForcedCover = (float[])cov.Clone();
                    var rng = new Random(23);
                    const int n = 1500;
                    double near = 0.0, colProd = 0.0;
                    var prodRule = new FieldColumnUnion.Rule
                    {
                        GlobalLvM = f.OverlapLengthM, HCellM = k.Step[2], AlphaMax = k.Step[0], CStep = k.Step[1], MinStepM = k.Step[3], NMax = k.Limits[0],
                        TMin = k.Limits[1], Requeries = (int)k.Limits[2], ClearFloorM = k.Floor2[0],
                    };
                    var far = new double[ws.Length];
                    for (int i = 0; i < n; i++)
                    {
                        float x = (float)(rng.NextDouble() * f.SampleDomainM), y = (float)(rng.NextDouble() * f.SampleDomainM);
                        int used;
                        near += FieldColumnUnion.MarchAlpha(f, x, y, FieldType.ThresholdLevelW0, fine, out used);
                        for (int j = 0; j < ws.Length; j++) far[j] += FieldColumnUnion.MarchAlpha(f, x, y, ws[j], rule, out used);
                        colProd += FieldColumnUnion.MarchAlpha(f, x, y, wV8, prodRule, out used);
                    }
                    Console.WriteLine("  column at V8 w with the product's L_v / h_cell / settings " + F(colProd / n));
                    var pr = new FieldRayMarch.Rule();
                    var counts = new FieldRayMarch.Counts();
                    f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                    double inner = 0.0;
                    const int m = 600;
                    for (int i = 0; i < m; i++)
                    {
                        double rho = rInner * Math.Sqrt(rng.NextDouble()), phi = 2.0 * Math.PI * rng.NextDouble();
                        float px = (float)(0.5 * cam.Width + rho * Math.Cos(phi) - 0.5), py = (float)(0.5 * cam.Height + rho * Math.Sin(phi) - 0.5);
                        inner += FieldRayMarch.Pixel(f, cam, place, k, px, py, (float)rng.NextDouble(), pr, counts);
                    }
                    // the nadir pixel of parallel cameras moved by up to +-20 km (the column under the camera; zenith <= 2.7 deg)
                    double nadir = 0.0;
                    var cn = new FieldRayMarch.Counts();
                    for (int i = 0; i < m; i++)
                    {
                        double dx = (rng.NextDouble() - 0.5) * 40000.0, dy = (rng.NextDouble() - 0.5) * 40000.0;
                        var cam2 = new MarchCamera(place.Up * (r + alt) + place.East * dx + place.North * dy, place.Up * -1.0, place.North, 60.0, 1920, 1080);
                        MarchConstants k2 = MarchConstants.Build(cam2, 1080, place, region, s, f.OverlapLengthM, 0);
                        k2.WidenToShell(cam2.Position);
                        nadir += FieldRayMarch.Pixel(f, cam2, place, k2, 0.5f * cam2.Width - 0.5f, 0.5f * cam2.Height - 0.5f, (float)rng.NextDouble(), pr, cn);
                    }
                    // THE FINE REFERENCE ALONG THE SAME RAYS: the inner ring's rays with a ~1.2 m footprint (display rows x 4000), N_max 4096 -
                    // the near field's own slant projected opacity (its sides included), by zenith-angle bin of the ring (screen radius thirds)
                    MarchConstants kf = MarchConstants.Build(cam, 1080 * 4000.0, place, region, s, f.OverlapLengthM, 0);
                    kf.WidenToShell(cam.Position);
                    kf.Limits[0] = 4096f;
                    f.ClearFootSlope = FieldRayMarch.Footprint(kf, 1f);
                    var fineBin = new double[3];
                    var prodBin = new double[3];
                    var nb = new int[3];
                    var cf = new FieldRayMarch.Counts();
                    for (int i = 0; i < m; i++)
                    {
                        double rho = rInner * Math.Sqrt(rng.NextDouble()), phi = 2.0 * Math.PI * rng.NextDouble();
                        float px = (float)(0.5 * cam.Width + rho * Math.Cos(phi) - 0.5), py = (float)(0.5 * cam.Height + rho * Math.Sin(phi) - 0.5);
                        float xi = (float)rng.NextDouble();
                        int b = Math.Min(2, (int)(3.0 * rho / rInner));
                        f.ClearFootSlope = FieldRayMarch.Footprint(kf, 1f);
                        fineBin[b] += FieldRayMarch.Pixel(f, cam, place, kf, px, py, xi, pr, cf);
                        f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                        prodBin[b] += FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, pr, counts);
                        nb[b]++;
                    }
                    var fl = new System.Text.StringBuilder("  inner ring by radius third (fine ~1 m / product): ");
                    double fa = 0.0, pa = 0.0;
                    for (int b = 0; b < 3; b++)
                    {
                        fl.Append(" " + F(fineBin[b] / Math.Max(1, nb[b])) + " / " + F(prodBin[b] / Math.Max(1, nb[b])));
                        fa += fineBin[b];
                        pa += prodBin[b];
                    }
                    fl.Append("; all " + F(fa / m) + " / " + F(pa / m) + "; fine cap hits " + cf.CapHits + ", queries/ray " + F(cf.Samples / (double)m)
                              + ", fine footprint at 5 000 km " + F(FieldRayMarch.Footprint(kf, (float)alt)));
                    Console.WriteLine(fl.ToString());
                    f.ClearFootSlope = 0f;
                    Console.WriteLine("  nadir pixel " + F(nadir / m) + " (queries/ray " + F(cn.Samples / (double)m) + "); OverlapLengthM " + F(f.OverlapLengthM)
                                      + "; product step alpha_max " + F(k.Step[0]) + " c_step " + F(k.Step[1]) + " h_cell " + F(k.Step[2]) + " min " + F(k.Step[3])
                                      + " N_max " + F(k.Limits[0]) + " T_min " + F(k.Limits[1]) + " requeries " + F(k.Limits[2]) + " clear floor " + F(k.Floor2[0])
                                      + "; shell r " + F(k.ShellR[0] - k.ShellR[2]) + " .. " + F(k.ShellR[1] - k.ShellR[2]));
                    double union = 1.0 - (1.0 - cov[0]) * (1.0 - cov[1]);
                    var line = new System.Text.StringBuilder("Cu " + F(cov[0]) + " Sc " + F(cov[1]) + " (union " + F(union) + "): near image " + F(near / n) + "; nadir column far alpha:");
                    for (int j = 0; j < ws.Length; j++) line.Append(" w " + F(ws[j]) + " " + F(far[j] / n));
                    line.Append("; V8 inner ring pixels " + F(inner / m) + " (queries/ray " + F(counts.Samples / (double)m) + ")");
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
    }
}
