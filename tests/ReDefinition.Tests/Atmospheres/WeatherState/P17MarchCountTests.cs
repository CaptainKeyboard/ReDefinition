using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.DensityField.Terrain;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Tests.Atmospheres.BodyParameters;
using ReDefinition.Tests.Atmospheres.DensityField;

namespace ReDefinition.Tests.Atmospheres.WeatherState
{
    // S0 P17 fix round, P17-CHECK C1 (F1: "the wider shell costs in sea views too"): CPU march sample counts (FieldRayMarch, the host's
    // product settings and region) per view, every 96th internal pixel, for
    //   OFF     no vertical map (the field before P17);
    //   BEFORE  the first P17 commit's rule: the map on and the march shell widened to every cell's real interval (RealRange), h_cell kept
    //           at the layer's depth, no lift tiles;
    //   AFTER   the fix: the map on, the flat shell, the segment extended only through lifted tiles (FieldShellLift / ShellLift).
    // The map is the game host's: the home raster (the 1 deg dump at L0, s_v 3.5) through FieldBuildInputs.Vertical (with its lift tiles).
    // BARS (coordinator, written before the run): map off = the old counts (here OFF is that code path; the twin is unchanged with no map);
    // map on over the sea within 2 % of the old counts: every ray whose segment the lift tiles do not change ("sea rays") marches exactly
    // OFF's samples, and AFTER's total stays within 2 % of OFF in the views whose rays stay over the sea (orbit_nadir, limb are reported).
    [TestClass]
    public class P17MarchCountTests
    {
        private static readonly string[] Views = { "ground_up", "flight_3km", "flight_20km", "orbit_nadir", "orbit_slant", "limb" };
        private const int Spacing = 96;

        private static string F(double v)
        {
            return v.ToString("0.000", CultureInfo.InvariantCulture);
        }

        [TestMethod]
        public void TheLiftedSegmentKeepsTheSeaViewsMarchAsBefore()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldVerticalMap before = f.Vertical;
            float slope0 = f.ClearFootSlope;
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, ScaleSheet.ProductVariant);
            TerrainRaster raster = P11TerrainRasterTests.HomeRaster();
            raster.Derive(sheet);
            StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(new[]
            {
                240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
            }).ColumnAt(StubPlace.LatitudeDeg));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            FieldVerticalMap vm = FieldBuildInputs.Vertical(f, stub, sheet, raster, S0MarchPoses.Place.RadiusM);
            double buildS = watch.Elapsed.TotalSeconds;
            Assert.IsNotNull(vm);
            float[] lift = vm.Lift;
            PlaceFrame place = S0MarchPoses.Place;
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier);
            OccupiedRegion flat = FieldHostFrame.RegionOf(f, place, f.GroundM);
            // BEFORE's region: every type's real interval (the first commit's RegionOf), h_cell kept at the layer depth
            double lo = double.MaxValue, hi = double.MinValue;
            foreach (FieldType t in f.Types)
            {
                float rLo, rHi;
                vm.RealRange(t.Index, t.BaseM, t.TopM, out rLo, out rHi);
                lo = Math.Min(lo, rLo);
                hi = Math.Max(hi, rHi);
            }
            var wide = new OccupiedRegion(lo, hi, flat.Centre, flat.RadiusM, flat.GroundM);
            float hCellFlat = (float)((flat.TopM - flat.BottomM) / s.VerticalCells);
            Console.WriteLine("vertical map + lift tiles built in " + buildS.ToString("0.00", CultureInfo.InvariantCulture) + " s (worker); lift tiles " + vm.LiftNx + " x " +
                              vm.LiftNy + " of " + F(vm.LiftTileM) + " m, largest lift " + F(vm.MaxLiftM) + " m; BEFORE's shell " + F(lo) + " .. " + F(hi) + " m");
            var fails = new List<string>();
            long skipChecks = 0, skipViolations = 0, offViolations = 0;
            try
            {
                foreach (string view in Views)
                {
                    MarchCamera cam = FieldSlicePoses.Pose(view, flat.TopM);
                    MarchConstants kFlat = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, flat, s, f.OverlapLengthM, 0);
                    MarchConstants kWide = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, wide, s, f.OverlapLengthM, 0);
                    kWide.Step[2] = hCellFlat;
                    long off = 0, bef = 0, aft = 0, seaOff = 0, seaAft = 0;
                    int rays = 0, seaRays = 0, seaDiffer = 0;
                    for (int py = Spacing / 2; py < cam.Height; py += Spacing)
                    for (int px = Spacing / 2; px < cam.Width; px += Spacing)
                    {
                        float xi = (float)((0.5 + 0.6180339887 * px + 0.7548776662 * py) % 1.0);
                        var cOff = new FieldRayMarch.Counts();
                        var cBef = new FieldRayMarch.Counts();
                        var cAft = new FieldRayMarch.Counts();
                        f.ClearFootSlope = FieldRayMarch.Footprint(kFlat, 1f);
                        f.Vertical = null;
                        FieldRayMarch.Pixel(f, cam, place, kFlat, px, py, xi, new FieldRayMarch.Rule { CheckSkipStepM = 50f }, cOff);
                        offViolations += cOff.SkipViolations;
                        f.Vertical = vm;
                        vm.Lift = null;
                        f.ClearFootSlope = FieldRayMarch.Footprint(kWide, 1f);
                        FieldRayMarch.Pixel(f, cam, place, kWide, px, py, xi, new FieldRayMarch.Rule(), cBef);
                        vm.Lift = lift;
                        f.ClearFootSlope = FieldRayMarch.Footprint(kFlat, 1f);
                        // every clear skip of AFTER checked at 50 m (the step above the lifted layer included)
                        FieldRayMarch.Pixel(f, cam, place, kFlat, px, py, xi, new FieldRayMarch.Rule { CheckSkipStepM = 50f }, cAft);
                        skipChecks += cAft.SkipChecks;
                        skipViolations += cAft.SkipViolations;
                        rays++;
                        off += cOff.Samples;
                        bef += cBef.Samples;
                        aft += cAft.Samples;
                        // a sea ray: the lift tiles leave its segment as the flat shell's
                        Double3 o = cam.Position, d = cam.Ray(px + 0.5, py + 0.5);
                        double a0, a1, e0, e1;
                        bool hit = SphereRoots(o, d, kFlat.ShellR[0], out a0, out a1);
                        e0 = a0;
                        e1 = a1;
                        bool has = FieldRayMarch.ShellLift(f, place, o, d, kFlat.ShellR[0], hit, ref e0, ref e1);
                        if (has == hit && e0 == a0 && e1 == a1)
                        {
                            seaRays++;
                            seaOff += cOff.Samples;
                            seaAft += cAft.Samples;
                            if (cOff.Samples != cAft.Samples) seaDiffer++;
                        }
                    }
                    double rel = off > 0 ? (double)aft / off - 1.0 : 0.0, relB = off > 0 ? (double)bef / off - 1.0 : 0.0;
                    double relSea = seaOff > 0 ? (double)seaAft / seaOff - 1.0 : 0.0;
                    Console.WriteLine(view + ": " + rays + " rays; samples per ray OFF " + F((double)off / rays) + ", BEFORE " + F((double)bef / rays) + " (" +
                                      (100.0 * relB).ToString("+0.0;-0.0", CultureInfo.InvariantCulture) + " %), AFTER " + F((double)aft / rays) + " (" +
                                      (100.0 * rel).ToString("+0.0;-0.0", CultureInfo.InvariantCulture) + " %); sea rays " + seaRays + " (AFTER vs OFF " +
                                      (100.0 * relSea).ToString("+0.00;-0.00", CultureInfo.InvariantCulture) + " %, rays with other counts " + seaDiffer + ")");
                    if (Math.Abs(relSea) > 0.02) fails.Add(view + " sea rays " + relSea);
                }
            }
            finally
            {
                f.Vertical = before;
                vm.Lift = lift;
                f.ClearFootSlope = slope0;
            }
            Console.WriteLine("clear skips checked at 50 m: AFTER " + skipChecks + " skips, " + skipViolations + " with cloud inside; OFF " + offViolations +
                              " with cloud inside");
            Assert.IsTrue(skipViolations <= offViolations, "the map adds no unsafe skip: " + skipViolations + " vs " + offViolations);
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }

        // Which lifted step makes the unsafe skips: AFTER with the tile step off, the cell step off, both off (no bars).
        [TestMethod, TestCategory("Explore")]
        public void ExploreUnsafeSkipsByStep()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, ScaleSheet.ProductVariant);
            TerrainRaster raster = P11TerrainRasterTests.HomeRaster();
            raster.Derive(sheet);
            StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(new[]
            {
                240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
            }).ColumnAt(StubPlace.LatitudeDeg));
            FieldVerticalMap vm = FieldBuildInputs.Vertical(f, stub, sheet, raster, S0MarchPoses.Place.RadiusM);
            PlaceFrame place = S0MarchPoses.Place;
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier);
            OccupiedRegion flat = FieldHostFrame.RegionOf(f, place, f.GroundM);
            FieldVerticalMap before = f.Vertical;
            float slope0 = f.ClearFootSlope;
            try
            {
                f.Vertical = vm;
                foreach (bool[] on in new[] { new[] { true, true }, new[] { false, true }, new[] { true, false }, new[] { false, false } })
                {
                    f.LiftTileStepOn = on[0];
                    f.LiftCellStepOn = on[1];
                    long viol = 0, skips = 0, samples = 0;
                    foreach (string view in Views)
                    {
                        MarchCamera cam = FieldSlicePoses.Pose(view, flat.TopM);
                        MarchConstants k = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, flat, s, f.OverlapLengthM, 0);
                        f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                        for (int py = Spacing / 2; py < cam.Height; py += Spacing)
                        for (int px = Spacing / 2; px < cam.Width; px += Spacing)
                        {
                            float xi = (float)((0.5 + 0.6180339887 * px + 0.7548776662 * py) % 1.0);
                            var c = new FieldRayMarch.Counts();
                            FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, new FieldRayMarch.Rule { CheckSkipStepM = 50f }, c);
                            if (c.SkipViolations > 0) Console.WriteLine("  " + view + " px " + px + " py " + py + ": " + c.SkipViolations);
                            viol += c.SkipViolations;
                            skips += c.SkipChecks;
                            samples += c.Samples;
                        }
                    }
                    Console.WriteLine("tile step " + on[0] + ", cell step " + on[1] + ": samples " + samples + ", skips " + skips + ", unsafe " + viol);
                }
            }
            finally
            {
                f.Vertical = before;
                f.LiftTileStepOn = true;
                f.LiftCellStepOn = true;
                f.ClearFootSlope = slope0;
            }
        }

        private static bool SphereRoots(Double3 o, Double3 d, double r, out double t0, out double t1)
        {
            double b = Double3.Dot(o, d), c = Double3.Dot(o, o) - r * r, disc = b * b - c;
            t0 = t1 = 0.0;
            if (disc < 0.0) return false;
            double q = Math.Sqrt(disc);
            t0 = -b - q;
            t1 = -b + q;
            return true;
        }
    }
}
