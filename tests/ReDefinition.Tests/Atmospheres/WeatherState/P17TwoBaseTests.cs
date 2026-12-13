using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.DensityField.Terrain;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Tests.Atmospheres.BodyParameters;
using ReDefinition.Tests.Atmospheres.DensityField;

namespace ReDefinition.Tests.Atmospheres.WeatherState
{
    // S0 P17 THE TWO-BASE TEST (S0-PLAN P17: "Varying cloud base between I1 texels: the field's per-type profile reads the base interpolated
    // per sample, with a two-base test (no seam, no cover jump at the texel edge) before generator I1 with varying bases feeds the field
    // (P20)"; Done "two-base test passes"), on the product field's CPU twin (DensityFieldSliceTests.Field, the calibrated dome N), and the
    // terrain transform on the home body's raster (the 1 deg dump at the L0 texels, P11's test raster).
    // TWO-BASE SETUP (own values): the Cu type's base offset 0 on the map texels west of x = -10 km and BaseStepM (150 m, 60 % of the Cu
    // layer's 250 m) east of it (FieldVerticalMap.TwoBase): the bilinear read ramps over the texel from -10.5 to -9.5 km. Transect: 60 strips of
    // 100 m from -13 to -7 km, StripColumns vertical columns each at random y in [-18, -8] km (the Cu field, cover 0.30 +- 0.05, away from the
    // high region and the deck), heights every 5 m through the layer and its shift; footprint 2 m, vertical rays.
    // MEASURES: per column the lowest height with c_vol > 0.5 (the cloud base) and whether the column holds cloud (projected cover). SEAM:
    // per column base(map) - base(flat field, same column) against the bilinear offset at the column; per strip the mean of that difference,
    // its step between neighbouring strips. COVER JUMP: per strip the projected cover with the map against the flat field's.
    // EXPECTATION BASELINE that must fail: the nearest-texel base (the flat field sampled at z - offset of the column's texel), the per-texel
    // constant base the plan rules out.
    [TestClass]
    public class P17TwoBaseTests
    {
        internal const float BaseStepM = 150f, EdgeXM = -10000f;
        private const float X0 = -13000f, StripM = 100f, Y0 = -18000f, Y1 = -8000f, DzM = 5f, WM = 2f;
        private const int Strips = 60, StripColumns = 80;

        private static string F(double v)
        {
            return v.ToString("0.000", CultureInfo.InvariantCulture);
        }

        // The column's lowest height with c_vol > 0.5 (NaN: no cloud) sampling the field at z - shift.
        private static float ColumnBase(DensityFieldSlice f, float x, float y, float zLo, float zHi, float shift)
        {
            float clear;
            for (float z = zLo; z <= zHi; z += DzM)
            {
                CoverageSample s = f.Sample(x, y, z - shift, WM, 0f, 0f, 0f, 1f, 0f, out clear);
                if (s.CVol > 0.5f) return z;
            }
            return float.NaN;
        }

        // the bilinear offset of the two-base map at x (texel centres every 1 km; the ramp between edge - 0.5 and edge + 0.5 km)
        private static float RampAt(float x, float edgeXM, float stepM)
        {
            float t = Math.Max(0f, Math.Min(1f, (x - (edgeXM - 500f)) / 1000f));
            return t * stepM;
        }

        [TestMethod]
        public void TwoBasesOnNeighbouringTexelsMeetWithoutSeamOrCoverJump()
        {
            TwoBase(0, BaseStepM, EdgeXM, Y0, Y1);
        }

        // S0 P20 (S0-PLAN P17 "a two-base test ... before generator I1 with varying bases feeds the field (P20)"; P20B-CHECK C5 "with the
        // two-base test of P17 on generator bases"): the same test with the LARGEST base step the generator's I1 puts between two neighbouring
        // texels by its land / ocean split (RegimeDiagnosis: base = h_eff + Lerp(land, ocean, water), RegimeReference CuBaseLand 1100 /
        // CuBaseOcean 600 and ScBaseLand 1000 / ScBaseOcean 600 reference m, / s_v of the product sheet): Cu 500 / 3.5 = 142.9 m over the Cu
        // field, Sc 400 / 3.5 = 114.3 m inside the stub's Sc deck (centre 40, -6 km; the edge at x 40 km, columns y in [-10, -2] km). The
        // h_eff part of a generator base is the terrain transform's, tested in TheTerrainTransformCarriesTheStubOntoTheRastersLand.
        [TestMethod]
        public void TwoGeneratorBasesMeetWithoutSeamOrCoverJump()
        {
            double sv = ScaleSheet.VerticalScale(ScaleSheet.ProductVariant);
            float cuStep = (float)((ReDefinition.Atmospheres.Regime.RegimeReference.CuBaseLand - ReDefinition.Atmospheres.Regime.RegimeReference.CuBaseOcean) / sv);
            float scStep = (float)((ReDefinition.Atmospheres.Regime.RegimeReference.ScBaseLand - ReDefinition.Atmospheres.Regime.RegimeReference.ScBaseOcean) / sv);
            Console.WriteLine("generator base steps (land - ocean / s_v " + F(sv) + "): Cu " + F(cuStep) + " m, Sc " + F(scStep) + " m");
            TwoBase(0, cuStep, EdgeXM, Y0, Y1);
            TwoBase(1, scStep, 40000f, -10000f, -2000f);
        }

        private static void TwoBase(int type, float stepM, float edgeXM, float y0, float y1)
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldType cu = f.Types[type];
            FieldVerticalMap before = f.Vertical;
            float hb = FieldVerticalMap.StubBlendDepthM(f.Types, f.GroundM, 3.5);
            FieldVerticalMap two = FieldVerticalMap.TwoBase(f.Map, type, 0f, stepM, edgeXM, f.GroundM, hb);
            float x0 = edgeXM - 3000f;
            Func<float, float> rampAt = x => RampAt(x, edgeXM, stepM);
            float zLo = cu.BaseM - 60f, zHi = cu.TopM + stepM + 60f;
            var mapBase = new double[Strips];
            var mapCover = new double[Strips];
            var flatCover = new double[Strips];
            var nearBase = new double[Strips];
            var both = new int[Strips];
            double worstColumn = 0.0;
            int columns = 0, covered = 0, differ = 0;
            var r = new Random(1717);
            try
            {
                for (int s = 0; s < Strips; s++)
                {
                    for (int c = 0; c < StripColumns; c++)
                    {
                        float x = x0 + (s + (float)r.NextDouble()) * StripM, y = y0 + (float)r.NextDouble() * (y1 - y0);
                        f.Vertical = null;
                        float bFlat = ColumnBase(f, x, y, zLo - stepM, zHi, 0f);
                        // the baseline: the nearest texel's offset (texel centres at edge - 0.5 and edge + 0.5 km)
                        float nearest = x < edgeXM ? 0f : stepM;
                        float bNear = ColumnBase(f, x, y, zLo, zHi, nearest);
                        // the definition: the flat field shifted by the bilinear offset at the column
                        float bShift = ColumnBase(f, x, y, zLo, zHi, rampAt(x));
                        f.Vertical = two;
                        float bMap = ColumnBase(f, x, y, zLo, zHi, 0f);
                        columns++;
                        bool same = float.IsNaN(bMap) ? float.IsNaN(bShift) : bMap == bShift;
                        if (!same) differ++;
                        if (!float.IsNaN(bMap)) mapCover[s] += 1.0;
                        if (!float.IsNaN(bFlat)) flatCover[s] += 1.0;
                        if (!float.IsNaN(bMap) && !float.IsNaN(bFlat) && !float.IsNaN(bNear))
                        {
                            covered++;
                            both[s]++;
                            float d = bMap - bFlat;
                            mapBase[s] += d;
                            nearBase[s] += bNear - bFlat;
                            worstColumn = Math.Max(worstColumn, Math.Abs(d - rampAt(x)));
                        }
                    }
                    mapCover[s] /= StripColumns;
                    flatCover[s] /= StripColumns;
                    if (both[s] > 0)
                    {
                        mapBase[s] /= both[s];
                        nearBase[s] /= both[s];
                    }
                }
            }
            finally
            {
                f.Vertical = before;
            }
            double worstStep = 0.0, worstNearStep = 0.0, worstCover = 0.0, worstStripErr = 0.0;
            double allowedStep = stepM * StripM / 1000.0 + 2.0 * DzM;
            for (int s = 0; s < Strips; s++)
            {
                float xc = x0 + (s + 0.5f) * StripM;
                worstCover = Math.Max(worstCover, Math.Abs(mapCover[s] - flatCover[s]));
                if (both[s] > 0) worstStripErr = Math.Max(worstStripErr, Math.Abs(mapBase[s] - rampAt(xc)));
                if (s > 0 && both[s] > 0 && both[s - 1] > 0)
                {
                    worstStep = Math.Max(worstStep, Math.Abs(mapBase[s] - mapBase[s - 1]));
                    worstNearStep = Math.Max(worstNearStep, Math.Abs(nearBase[s] - nearBase[s - 1]));
                }
            }
            double meanMap = 0.0, meanFlat = 0.0, zoneMap = 0.0, zoneFlat = 0.0;
            int zone = 0;
            for (int s = 0; s < Strips; s++)
            {
                meanMap += mapCover[s] / Strips;
                meanFlat += flatCover[s] / Strips;
                // the zone of the ramp and one texel either side (x within 1.5 km of the edge)
                float xc = x0 + (s + 0.5f) * StripM;
                if (Math.Abs(xc - edgeXM) <= 1500f)
                {
                    zoneMap += mapCover[s];
                    zoneFlat += flatCover[s];
                    zone++;
                }
            }
            zoneMap /= zone;
            zoneFlat /= zone;
            Console.WriteLine("two-base (type " + cu.Name + "): " + columns + " columns, " + covered + " with cloud in all three; base offset " + F(stepM) + " m over the texel at x " + edgeXM + " m");
            Console.WriteLine("  DEFINITION: columns whose base with the map differs from the flat field shifted by the bilinear offset: " + differ + " of " + columns);
            Console.WriteLine("  SEAM: per column |base(map) - base(flat) - bilinear offset| max " + F(worstColumn) + " m (height step " + DzM + " m); per strip mean max " +
                              F(worstStripErr) + " m; strip-to-strip step max " + F(worstStep) + " m (allowed " + F(allowedStep) + " m = ramp over a strip + 2 height steps)");
            Console.WriteLine("  BASELINE nearest-texel base: strip-to-strip step max " + F(worstNearStep) + " m (must exceed the allowed step)");
            Console.WriteLine("  COVER: projected cover in the edge zone (|x - edge| <= 1.5 km, " + zone * StripColumns + " columns) map " + F(zoneMap) + ", flat " + F(zoneFlat) +
                              "; whole transect map " + F(meanMap) + ", flat " + F(meanFlat) + "; per strip |map - flat| max " + F(worstCover) +
                              " (one column of " + StripColumns + " = " + F(1.0 / StripColumns) + "; the flat field read on another 5 m height grid)");
            for (int s = 25; s < 36; s++)
                Console.WriteLine("    strip x " + (x0 + (s + 0.5f) * StripM).ToString("0") + ": base shift " + F(mapBase[s]) + " (bilinear " + F(rampAt(x0 + (s + 0.5f) * StripM)) +
                                  "), nearest " + F(nearBase[s]) + "; cover " + F(mapCover[s]) + " / flat " + F(flatCover[s]) + "; columns " + both[s]);
            Assert.IsTrue(covered > 1000, "enough clouded columns: " + covered);
            Assert.IsTrue(differ <= columns / 200, "the map's field is the flat field shifted by the per-sample offset (float rounding of the offset only): " + differ);
            Assert.IsTrue(worstStripErr <= DzM, "every strip's base moved by the bilinear offset (within one height step): " + worstStripErr);
            Assert.IsTrue(worstStep <= allowedStep, "no seam: strip step " + worstStep);
            Assert.IsTrue(worstNearStep > allowedStep, "the nearest-texel baseline shows the seam: " + worstNearStep);
            // no cover jump (F3's 2 % bar on the zone's projected cover; the per-strip difference is the flat field's other height grid, at
            // most 2 columns of 80 by the definition check above, which finds the map's columns equal to the shifted flat field's)
            Assert.IsTrue(Math.Abs(zoneMap - zoneFlat) <= 0.02, "no cover jump in the edge zone: " + zoneMap + " vs " + zoneFlat);
            Assert.IsTrue(worstCover <= 2.0 / StripColumns + 1e-9, "per strip: " + worstCover);
        }

        // The clear distance with the two-base map stays safe at the texel edge: from random points (slanted rays) the ball of the returned
        // radius holds no cloud (taps along six directions).
        [TestMethod]
        public void TheClearDistanceStaysSafeAcrossTheTwoBases()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldVerticalMap before = f.Vertical;
            float hb = FieldVerticalMap.StubBlendDepthM(f.Types, f.GroundM, 3.5);
            f.Vertical = FieldVerticalMap.TwoBase(f.Map, 0, 0f, BaseStepM, EdgeXM, f.GroundM, hb);
            var r = new Random(99);
            int withClear = 0, taps = 0;
            try
            {
                for (int n = 0; n < 4000; n++)
                {
                    float x = EdgeXM - 1500f + (float)r.NextDouble() * 3000f, y = Y0 + (float)r.NextDouble() * (Y1 - Y0);
                    float z = (float)(r.NextDouble() * 800.0);
                    float vx = 0.6f, vy = 0f, vz = n % 2 == 0 ? 0.8f : -0.8f, clear;
                    CoverageSample s = f.Sample(x, y, z, WM, 4f, vx, vy, vz, 0f, out clear);
                    if (s.CVol > 0f || !(clear > 0f)) continue;
                    withClear++;
                    float[][] dirs = { new[] { 1f, 0f, 0f }, new[] { -1f, 0f, 0f }, new[] { 0f, 1f, 0f }, new[] { 0f, 0f, 1f }, new[] { 0f, 0f, -1f }, new[] { 0.6f, 0f, 0.8f } };
                    foreach (float[] d in dirs)
                    for (int k = 1; k <= 8; k++)
                    {
                        float t = clear * k / 8f * 0.999f, c2;
                        CoverageSample q = f.Sample(x + d[0] * t, y + d[1] * t, z + d[2] * t, WM, 4f, vx, vy, vz, 0f, out c2);
                        taps++;
                        Assert.IsTrue(!(q.CVol > 1e-6f), "cloud inside the clear ball at " + t + " of " + clear + " m from (" + x + ", " + y + ", " + z + ")");
                    }
                }
            }
            finally
            {
                f.Vertical = before;
            }
            Console.WriteLine("clear ball with the two-base map: " + withClear + " points with a clear distance, " + taps + " taps, no cloud");
            Assert.IsTrue(withClear > 500);
        }

        // THE TERRAIN TRANSFORM ON THE HOME BODY'S RASTER (P11's raster from the game's 1 deg dump, h_eff derived at s_v 3.5): the vertical map
        // of the field's weather-map grid about StubPlace (FieldBuildInputs.Vertical), what it does to the stub's Cu layer over land, the
        // field's density below the real ground, the march shell and the light volume's frame.
        [TestMethod]
        public void TheTerrainTransformCarriesTheStubOntoTheRastersLand()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            TerrainRaster raster = P11TerrainRasterTests.HomeRaster();
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, ScaleSheet.ProductVariant);
            raster.Derive(sheet);
            Assert.IsNotNull(raster.HEff, raster.HEffNote);
            var stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(new[]
            {
                240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
            }).ColumnAt(StubPlace.LatitudeDeg));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            FieldVerticalMap vm = FieldBuildInputs.Vertical(f, stub, sheet, raster, 600000.0);
            double buildS = watch.Elapsed.TotalSeconds;
            Assert.IsNotNull(vm);
            int sea = 0, land = 0;
            double hMax = 0.0, dMax = double.MinValue, dMin = double.MaxValue;
            for (int j = 0; j < vm.Ny; j++)
            for (int i = 0; i < vm.Nx; i++)
            {
                float he = vm.Value(i, j, FieldVerticalMap.ChH), d = vm.Value(i, j, FieldVerticalMap.ChD);
                if (he == 0f && d == 0f) sea++;
                else land++;
                hMax = Math.Max(hMax, he);
                dMax = Math.Max(dMax, d);
                dMin = Math.Min(dMin, d);
                Assert.AreEqual(vm.Value(i, j, 0), he - f.GroundM, 0.5f, "the stub's offset h_eff - ground");
            }
            double share, landShare;
            vm.BaseInRock(0, f.Types[0].BaseM, out share, out landShare);
            Console.WriteLine("vertical map " + vm.Nx + "^2 on the raster in " + buildS.ToString("0.0", CultureInfo.InvariantCulture) + " s: sea texels " + sea + ", land " + land +
                              "; h_eff max " + F(hMax) + " m, Delta " + F(dMin) + " .. " + F(dMax) + " m; H_b " + F(vm.BlendDepthM) + " m");
            Console.WriteLine("Cu base (type frame " + F(f.Types[0].BaseM) + " m) inside rock on " + (100.0 * landShare).ToString("0.0", CultureInfo.InvariantCulture) +
                              " % of the land texels (" + (100.0 * share).ToString("0.0", CultureInfo.InvariantCulture) + " % of the map)");
            Assert.IsTrue(sea > 0 && land > 0, "the map holds sea and land");
            // the stub place itself is over the sea (P03): identity there
            var s4 = new float[4];
            vm.Sample(0f, 0f, s4);
            Assert.AreEqual(0f, s4[FieldVerticalMap.ChD], "Delta 0 at the stub place (sea)");

            FieldVerticalMap before = f.Vertical;
            f.Vertical = vm;
            var r = new Random(3);
            int landCols = 0, aboveGround = 0, below = 0, cloudyLand = 0, cloudyFlat = 0;
            try
            {
                // land columns: no density below the real ground; where the layer clears the ground, cloud above it
                for (int n = 0; n < 200000 && landCols < 3000; n++)
                {
                    float x = (float)((r.NextDouble() - 0.5) * 400000.0), y = (float)((r.NextDouble() - 0.5) * 400000.0);
                    vm.Sample(x, y, s4);
                    if (s4[FieldVerticalMap.ChD] == 0f && s4[FieldVerticalMap.ChH] == 0f) continue;
                    var m4 = new float[4];
                    f.Map.Sample(x, y, m4);
                    if (!(m4[0] > 0.1f)) continue;
                    landCols++;
                    float ground = s4[FieldVerticalMap.ChH] + s4[FieldVerticalMap.ChD], clear;
                    for (float z = ground - 300f; z < ground; z += 25f)
                    {
                        CoverageSample q = f.Sample(x, y, z, WM, 0f, 0f, 0f, 1f, 0f, out clear);
                        if (q.CVol > 0f) below++;
                    }
                    float baseReal = ReDefinition.Atmospheres.WeatherState.TerrainTransform.Forward(f.Types[0].BaseM + s4[0], s4[FieldVerticalMap.ChH], s4[FieldVerticalMap.ChD], vm.BlendDepthM);
                    if (baseReal > ground)
                    {
                        aboveGround++;
                        float top = ReDefinition.Atmospheres.WeatherState.TerrainTransform.Forward(f.Types[0].TopM + s4[0], s4[FieldVerticalMap.ChH], s4[FieldVerticalMap.ChD], vm.BlendDepthM);
                        for (float z = ground; z < top + 50f; z += 10f)
                        {
                            CoverageSample q = f.Sample(x, y, z, WM, 0f, 0f, 0f, 1f, 0f, out clear);
                            if (q.CVol > 0.5f)
                            {
                                cloudyLand++;
                                break;
                            }
                        }
                        // the same column of the flat field (the stub's layer over the sea frame): how often it holds cloud
                        f.Vertical = null;
                        for (float z = f.Types[0].BaseM - 50f; z < f.Types[0].TopM + 50f; z += 10f)
                        {
                            CoverageSample q = f.Sample(x, y, z, WM, 0f, 0f, 0f, 1f, 0f, out clear);
                            if (q.CVol > 0.5f)
                            {
                                cloudyFlat++;
                                break;
                            }
                        }
                        f.Vertical = vm;
                    }
                }
                // P17-CHECK C1: the march shell stays the flat layer's (FieldHostFrame.RegionOf); the lift tiles bound every cell's real
                // top: at random land points the cell's real slab top lies within the flat slab top + the dilated lift
                PlaceFrame place = FieldHostFrame.PlaceOn(600000.0);
                OccupiedRegion region = FieldHostFrame.RegionOf(f, place, f.GroundM);
                Assert.AreEqual(Math.Max(f.Types[0].TopM, f.Types[1].TopM), region.TopM, 1e-3, "the flat shell");
                Assert.IsNotNull(vm.Lift, "FieldBuildInputs.Vertical prepares the lift tiles");
                // every MATERIAL point (not inside rock) of every type's slab at random places lies below the flat top + the lift there
                double worstMargin = double.MaxValue;
                float flatTop = Math.Max(f.Types[0].TopM, f.Types[1].TopM);
                int material = 0;
                for (int n = 0; n < 40000; n++)
                {
                    float x = (float)((r.NextDouble() - 0.5) * 1000000.0), y = (float)((r.NextDouble() - 0.5) * 1000000.0);
                    vm.Sample(x, y, s4);
                    foreach (FieldType t in f.Types)
                    {
                        float lo = t.BaseM - DensityFieldSlice.LumpClamp * t.BaseLumpM - 0.5f * t.BandM, hi = t.TopM + 0.5f * t.BandM;
                        for (int q = 0; q <= 8; q++)
                        {
                            float zType = lo + (hi - lo) * q / 8f;
                            float zr = ReDefinition.Atmospheres.WeatherState.TerrainTransform.Forward(zType + s4[t.Index], s4[FieldVerticalMap.ChH], s4[FieldVerticalMap.ChD], vm.BlendDepthM);
                            if (ReDefinition.Atmospheres.WeatherState.TerrainTransform.Rock(zr, s4[FieldVerticalMap.ChH], s4[FieldVerticalMap.ChD])) continue;
                            material++;
                            if (zr > flatTop + 0.5f * t.BandM) worstMargin = Math.Min(worstMargin, flatTop + vm.LiftAt(x, y) - zr);
                        }
                    }
                }
                Console.WriteLine("material points " + material);
                Console.WriteLine("lift tiles " + vm.LiftNx + " x " + vm.LiftNy + " of " + F(vm.LiftTileM) + " m, largest lift " + F(vm.MaxLiftM) +
                                  " m; smallest margin (flat top + lift - real material height, lifted points) " + F(worstMargin) + " m");
                Assert.IsTrue(worstMargin >= -1e-3, "the lift bounds the real top: " + worstMargin);
                // the light volume's frame: RealZ(FrameZ(z)) = z in air
                float zb, zt;
                FieldLightVolume.ShellRange(f, out zb, out zt);
                var lv = new FieldLightVolume(0f, 0f, zb, zt, 0.3f, 0.2f, 0.9f) { Vertical = vm };
                double worstFrame = 0.0;
                for (int n = 0; n < 5000; n++)
                {
                    float x = (float)((r.NextDouble() - 0.5) * 400000.0), y = (float)((r.NextDouble() - 0.5) * 400000.0);
                    vm.Sample(x, y, s4);
                    float z = s4[FieldVerticalMap.ChH] + s4[FieldVerticalMap.ChD] + (float)(r.NextDouble() * 3000.0);
                    worstFrame = Math.Max(worstFrame, Math.Abs(lv.RealZ(x, y, lv.FrameZ(x, y, z)) - z));
                }
                Console.WriteLine("light volume frame: |RealZ(FrameZ(z)) - z| max " + F(worstFrame) + " m");
                Assert.IsTrue(worstFrame <= 0.05, "frame round trip " + worstFrame);
            }
            finally
            {
                f.Vertical = before;
            }
            Console.WriteLine("land columns with Cu cover > 0.1: " + landCols + "; Cu base above the real ground in " + aboveGround + ", of those with cloud " + cloudyLand +
                              " (the same columns of the flat field: " + cloudyFlat + "); samples with density below the real ground " + below);
            Assert.IsTrue(landCols > 500);
            Assert.AreEqual(0, below, "no density inside rock");
            // where the lifted layer's base clears the ground, its columns hold cloud about as often as the flat layer's (the top part of a
            // column whose lower part is inside rock may still be cut)
            Assert.IsTrue(cloudyLand >= 0.8 * cloudyFlat && cloudyFlat > 100, "the lifted layer holds cloud over land: " + cloudyLand + " vs flat " + cloudyFlat);
        }
    }
}
