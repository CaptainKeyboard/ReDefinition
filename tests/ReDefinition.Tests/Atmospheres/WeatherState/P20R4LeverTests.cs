using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.DensityField.I1Input;
using ReDefinition.Atmospheres.DensityField.Terrain;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.BodyParameters;
using ReDefinition.Tests.Atmospheres.DensityField;
using ReDefinition.Tests.Atmospheres.MoistureTests;

namespace ReDefinition.Tests.Atmospheres.WeatherState
{
    // S0 P20 R4 THE TWO EXACT LEVERS (FIELD-I1-R4-REPORT 2; S0 gate (b) class "none"):
    //   (a) the cell bake: the per-cell cover and vertical-map ranges from a table built once per weather build (CPU Terrain.FieldCellTable,
    //       GPU kernel CellBake) instead of the gathers per clear sample;
    //   (b) the slabs first: a march query outside every type's clear-distance slab skips its density loop (DensityFieldSlice.SlabSkipOn,
    //       GPU CloudFieldDome.cginc FieldSampleDome).
    // EXACT means: every ray of the CPU march gives the SAME sample positions, the same density (c_vol, k, r, L_par), the same clear distance
    // at every query, and the same alpha and radiance, bit for bit, with the levers on and off. Rays: every 80th internal pixel of all eight
    // S0 poses (S0Views.PoseIds) with a per-pixel STBN-like offset, the CPU march with the host's product settings and region; two weather
    // states: the painted stub on the game host's vertical map, and the I1 state of P20TopBoundTests (regime heights on the body's terrain,
    // the k20 MCS Ns core of UT 12445200). The run also prints the work split per pose (the estimate's counts, FIELD-I1-R4-REPORT 3).
    [TestClass]
    public class P20R4LeverTests
    {
        private const int Spacing = 80;

        private static string F(double v, string f = "0.000") { return v.ToString(f, CultureInfo.InvariantCulture); }

        private static bool Same(float a, float b)
        {
            return a == b || (float.IsNaN(a) && float.IsNaN(b));
        }

        private static FieldVerticalMap I1Vertical(DensityFieldSlice f, FieldVerticalMap terrain, PlaceFrame place)
        {
            SkeletonBody body = P19RdfTests.Kerbin().Body;
            return FieldI1Reader.Build(f.Map, terrain, f.Types, f.GroundM, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, place.RadiusM,
                P20TopBoundTests.Keyframe(600.0, body, place), P20TopBoundTests.Keyframe(1200.0, body, place), 900.0, f.OverlapLengthM).Vertical;
        }

        private static FieldVerticalMap TerrainMap(DensityFieldSlice f)
        {
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, ScaleSheet.ProductVariant);
            TerrainRaster raster = P11TerrainRasterTests.HomeRaster();
            raster.Derive(sheet);
            StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(new[]
            {
                240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
            }).ColumnAt(StubPlace.LatitudeDeg));
            return FieldBuildInputs.Vertical(f, stub, sheet, raster, S0MarchPoses.Place.RadiusM);
        }

        [TestMethod]
        public void TheCellTableHoldsTheValuesTheSampleReadsPerCell()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldVerticalMap before = f.Vertical;
            byte[] mapBefore = (byte[])f.Map.Rgba.Clone();
            try
            {
                f.Vertical = I1Vertical(f, TerrainMap(f), S0MarchPoses.Place);
                var table = new FieldCellTable(f.Map, f.Vertical);
                var rng = new Random(44);
                var lo = new float[4];
                var hi = new float[4];
                var dh = new float[2];
                var tlo = new float[4];
                var thi = new float[4];
                var tdh = new float[2];
                float span = f.Map.Nx * f.Map.TexelM;
                int bad = 0, n = 200000;
                for (int i = 0; i < n; i++)
                {
                    // the map and a margin of 5 % beyond it on every side (the clamped border cells)
                    float x = f.Map.OriginXM + (float)((rng.NextDouble() * 1.1 - 0.05) * span), y = f.Map.OriginYM + (float)((rng.NextDouble() * 1.1 - 0.05) * span);
                    float a0, a1, b0, b1, e, c0, c1, d0, d1;
                    f.Map.CellBound(x, y, out a0, out a1, out b0, out b1, out e);
                    int k = table.Cell(x, y);
                    table.Covers(k, out c0, out c1, out d0, out d1);
                    f.Vertical.CellRange(x, y, lo, hi, dh);
                    table.Ranges(k, tlo, thi, tdh);
                    bool ok = Same(a0, c0) && Same(a1, c1) && Same(b0, d0) && Same(b1, d1) && Same(e, f.Map.CellEdgeM(x, y)) && Same(dh[0], tdh[0]) && Same(dh[1], tdh[1]);
                    for (int c = 0; c < 4; c++) ok &= Same(lo[c], tlo[c]) && Same(hi[c], thi[c]);
                    if (!ok) bad++;
                }
                Console.WriteLine("cell table: " + n + " points (map + 5 % margin), cells " + table.CellsX + " x " + table.CellsY + ", differing from the per-sample reads: " + bad);
                Assert.AreEqual(0, bad, "the table differs from CellBound / CellRange");
            }
            finally
            {
                Buffer.BlockCopy(mapBefore, 0, f.Map.Rgba, 0, mapBefore.Length);
                f.Vertical = before;
            }
        }

        [TestMethod]
        public void TheLeversKeepEverySamplePositionDensityAndAlpha()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldVerticalMap before = f.Vertical;
            float slope0 = f.ClearFootSlope;
            byte[] mapBefore = (byte[])f.Map.Rgba.Clone();
            PlaceFrame place = S0MarchPoses.Place;
            MarchSettings s = FieldHostFrame.ProductSettings();
            OccupiedRegion flat = FieldHostFrame.RegionOf(f, place, f.GroundM);
            double sv = ScaleSheet.VerticalScale(ScaleSheet.ProductVariant);
            var fails = new List<string>();
            long skipsTotal = 0;
            try
            {
                FieldVerticalMap terrain = TerrainMap(f);
                foreach (string state in new[] { "stub", "I1 UT 12445200 (regime heights, MCS Ns core)" })
                {
                    f.Vertical = state == "stub" ? terrain : I1Vertical(f, terrain, place);
                    f.BakeCells();
                    foreach (string view in S0Views.PoseIds)
                    {
                        MarchCamera cam = S0Views.Camera(view, flat.TopM, sv);
                        MarchConstants k = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, flat, s, f.OverlapLengthM, 0);
                        f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                        var cOn = new FieldRayMarch.Counts();
                        int rays = 0, rayFails = 0;
                        long queries = 0;
                        string first = null;
                        for (int py = Spacing / 2; py < cam.Height; py += Spacing)
                        for (int px = Spacing / 2; px < cam.Width; px += Spacing)
                        {
                            float xi = (float)((0.5 + 0.6180339887 * px + 0.7548776662 * py) % 1.0);
                            var qOff = new List<float[]>();
                            var qOn = new List<float[]>();
                            float lumOff, lumOn;
                            f.SlabSkipOn = false;
                            FieldCellTable keep = f.Cells;
                            f.Cells = null;
                            float aOff = FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, new FieldRayMarch.Rule { Queries = qOff }, new FieldRayMarch.Counts(), out lumOff);
                            f.SlabSkipOn = true;
                            f.Cells = keep;
                            float aOn = FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, new FieldRayMarch.Rule { Queries = qOn }, cOn, out lumOn);
                            rays++;
                            queries += qOn.Count;
                            string why = null;
                            if (qOff.Count != qOn.Count) why = "query count " + qOff.Count + " vs " + qOn.Count;
                            for (int i = 0; why == null && i < qOff.Count; i++)
                                for (int c = 0; c < qOff[i].Length; c++)
                                    if (!Same(qOff[i][c], qOn[i][c]))
                                    {
                                        why = "query " + i + " value " + c + ": " + qOff[i][c].ToString("R", CultureInfo.InvariantCulture) + " vs " + qOn[i][c].ToString("R", CultureInfo.InvariantCulture);
                                        break;
                                    }
                            if (why == null && (!Same(aOff, aOn) || !Same(lumOff, lumOn))) why = "alpha / radiance " + aOff + " / " + lumOff + " vs " + aOn + " / " + lumOn;
                            if (why != null)
                            {
                                rayFails++;
                                if (first == null) first = "(" + px + ", " + py + ") " + why;
                            }
                        }
                        skipsTotal += cOn.SlabSkips;
                        double n = cOn.Samples, cloudy = cOn.CloudySamples, skipped = cOn.SlabSkips;
                        Console.WriteLine(state + " " + view + ": " + rays + " rays, queries " + queries + "; per ray: samples " + F(n / rays) + ", cloudy " + F(cloudy / rays)
                                          + ", clear " + F((n - cloudy) / rays) + " of them skipped (outside every slab) " + F(skipped / rays) + ", clear in a slab "
                                          + F((n - cloudy - skipped) / rays) + "; cloudy with the slabs first (the lever's overhead) " + F(cOn.SlabFirstCloudy / (double)rays)
                                          + "; mean alpha " + F(cOn.Alpha / rays) + "; rays not identical " + rayFails);
                        if (rayFails > 0) fails.Add(state + " " + view + ": " + rayFails + " of " + rays + " rays differ, first " + first);
                    }
                }
            }
            finally
            {
                Buffer.BlockCopy(mapBefore, 0, f.Map.Rgba, 0, mapBefore.Length);
                f.Vertical = before;
                f.ClearFootSlope = slope0;
                f.SlabSkipOn = true;
                f.Cells = null;
            }
            // EXPECTATION BASELINE: the lever acted (samples were skipped), so the identity is no comparison of one path with itself
            Assert.IsTrue(skipsTotal > 0, "no sample skipped its density: the check is blind");
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }
    }
}
