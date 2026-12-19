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

        // An I1 state with the regime's own height law on the home body's terrain (as P20TopBoundTests: bases h_E + lerp(land, ocean,
        // water), Cu 1 000 ref m deep, Sc 300) and uniform amounts, through the game's reader (FieldI1Reader.Build: the map's covers, the
        // vertical map with the types' base offsets and the lift tiles)
        private static FieldI1Keyframe Keyframe(double ut, SkeletonBody b, PlaceFrame place, float cu, float sc)
        {
            var raw = new byte[I1Layout.KeyframeBytes()];
            for (int i = 0; i < L0Cube.Count; i++)
            {
                double la, lo;
                L0Cube.LatLon(i, out la, out lo);
                double x, y, z;
                place.Chart(PlaceFrame.Direction(la, lo) * place.RadiusM, out x, out y, out z);
                var r = new I1Record();
                if (Math.Abs(x) < 700000.0 && Math.Abs(y) < 700000.0 && z > -50000.0)
                {
                    double lat = la * Math.PI / 180.0, lon = lo * Math.PI / 180.0;
                    double hE = Math.Max(0.0, b.HEffAt(lat, lon) * b.Sv), water = b.WaterAt(lat, lon);
                    r.Amount[OverlapRule.GCu] = cu;
                    r.BaseM[OverlapRule.GCu] = (float)((hE + RegimeReference.CuBaseLand + (RegimeReference.CuBaseOcean - RegimeReference.CuBaseLand) * water) / b.Sv);
                    r.TopM[OverlapRule.GCu] = r.BaseM[OverlapRule.GCu] + (float)(1000.0 / b.Sv);
                    r.Amount[OverlapRule.GSc] = sc;
                    r.BaseM[OverlapRule.GSc] = (float)((hE + RegimeReference.ScBaseLand + (RegimeReference.ScBaseOcean - RegimeReference.ScBaseLand) * water) / b.Sv);
                    r.TopM[OverlapRule.GSc] = r.BaseM[OverlapRule.GSc] + (float)(300.0 / b.Sv);
                    r["total_cover"] = 1f;
                }
                I1Layout.Pack(r, raw, i * I1Layout.StrideBytes);
            }
            return FieldI1Keyframe.FromBytes(raw, ut);
        }

        [TestMethod]
        [TestCategory("Explore")]
        public void ExploreV8PixelsOverTheVerticalMap()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldVerticalMap vBefore = f.Vertical;
            byte[] mapBefore = (byte[])f.Map.Rgba.Clone();
            bool useBefore = f.UseCoverMap;
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, ScaleSheet.ProductVariant);
            TerrainRaster raster = P11TerrainRasterTests.HomeRaster();
            raster.Derive(sheet);
            StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(new[]
            {
                240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
            }).ColumnAt(StubPlace.LatitudeDeg));
            PlaceFrame place = S0MarchPoses.Place;
            FieldVerticalMap terrain = FieldBuildInputs.Vertical(f, stub, sheet, raster, place.RadiusM);
            SkeletonBody body = P19RdfTests.Kerbin().Body;
            double r0 = place.RadiusM, alt = 5.0e6;
            var cam = new MarchCamera(place.Up * (r0 + alt), place.Up * -1.0, place.North, 60.0, 1920, 1080);
            OccupiedRegion region = FieldHostFrame.RegionOf(f, place, f.GroundM);
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium);
            double ang = Math.Asin(r0 / (r0 + alt));
            double rPx = Math.Tan(ang) / cam.TanY * 0.5 * cam.Height * 0.98;
            try
            {
                f.UseCoverMap = true;
                foreach (float[] amt in new[] { new[] { 0.4f, 0f }, new[] { 0f, 0.6f } })
                {
                    FieldI1Reader.Result res = FieldI1Reader.Build(f.Map, terrain, f.Types, f.GroundM, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, place.RadiusM,
                        Keyframe(600.0, body, place, amt[0], amt[1]), Keyframe(1200.0, body, place, amt[0], amt[1]), 900.0, f.OverlapLengthM);
                    f.Vertical = res.Vertical;
                    // the bound: 0 the region's sphere about the chart (before GF3), 1 the shell-wide bound at the flat top (GF3 .. gf-pkg-3), 2
                    // the shell-wide bound at the lifted top (gf-pkg-4)
                    foreach (int variant in new[] { 0, 1, 2, 3 })
                    {
                        bool vert = variant > 0;
                        int bound = variant == 0 ? 1 : variant - 1;
                        f.Vertical = vert ? res.Vertical : null;
                        MarchConstants k = MarchConstants.Build(cam, 1080, place, region, s, f.OverlapLengthM, 0);
                        if (bound == 1) k.WidenToShell(cam.Position);
                        if (bound == 2) k.WidenToShell(cam.Position, res.Vertical.MaxLiftM + FieldHostFrame.WideBoundMarginM);
                        f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                        var rng = new Random(23);
                        var rule = new FieldRayMarch.Rule();
                        var counts = new FieldRayMarch.Counts();
                        double sumA = 0.0, sumD = 0.0;
                        int n = 0;
                        for (int i = 0; i < 400; i++)
                        {
                            double rho = rPx * Math.Sqrt(rng.NextDouble()), phi = 2.0 * Math.PI * rng.NextDouble();
                            float px = (float)(0.5 * cam.Width + rho * Math.Cos(phi) - 0.5), py = (float)(0.5 * cam.Height + rho * Math.Sin(phi) - 0.5);
                            // the drawable cover at the ray's point at the types' middle height (the k20b row's definition, nearest texel)
                            Double3 o = cam.Position, d = cam.Ray(px + 0.5, py + 0.5);
                            double rr = r0 + 250.0, bq = Double3.Dot(o, d), disc = bq * bq - (Double3.Dot(o, o) - rr * rr);
                            if (disc < 0.0) continue;
                            Double3 hit = o + d * (-bq - Math.Sqrt(disc));
                            double cx, cy, cz;
                            place.Chart(hit, out cx, out cy, out cz);
                            int ti = (int)Math.Floor((cx - f.Map.OriginXM) / f.Map.TexelM), tj = (int)Math.Floor((cy - f.Map.OriginYM) / f.Map.TexelM);
                            if (ti < 0 || tj < 0 || ti >= f.Map.Nx || tj >= f.Map.Ny) continue;
                            int idx = (tj * f.Map.Nx + ti) * 4;
                            double cu = f.Map.Rgba[idx] / 255.0, sc = f.Map.Rgba[idx + 1] / 255.0;
                            sumD += 1.0 - (1.0 - cu) * (1.0 - sc);
                            sumA += FieldRayMarch.Pixel(f, cam, place, k, px, py, (float)rng.NextDouble(), rule, counts);
                            n++;
                        }
                        string[] bounds = { "region sphere", "shell-wide, flat top", "shell-wide, lifted top" };
                        Console.WriteLine("I1 Cu " + F(amt[0]) + " Sc " + F(amt[1]) + (vert ? " WITH" : " without") + " the vertical map, bound " + bounds[bound] + " (max lift "
                                          + F(res.Vertical != null ? res.Vertical.MaxLiftM : 0f) + " m, base below shell " + res.BaseBelowShellTexels
                                          + " texels): rays " + n + ", drawable " + F(sumD / n) + ", realised " + F(sumA / n) + " (" + F(sumA / Math.Max(sumD, 1e-9))
                                          + "), queries/ray " + F(counts.Samples / (double)Math.Max(n, 1)));
                    }
                }
            }
            finally
            {
                f.Vertical = vBefore;
                Array.Copy(mapBefore, f.Map.Rgba, mapBefore.Length);
                f.UseCoverMap = useBefore;
                f.ClearFootSlope = 0f;
            }
        }
    }
}
