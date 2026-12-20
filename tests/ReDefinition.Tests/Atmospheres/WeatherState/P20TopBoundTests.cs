using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.DensityField.I1Input;
using ReDefinition.Atmospheres.DensityField.Terrain;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.BodyParameters;
using ReDefinition.Tests.Atmospheres.DensityField;
using ReDefinition.Tests.Atmospheres.MoistureTests;

namespace ReDefinition.Tests.Atmospheres.WeatherState
{
    // S0 P20 R3 DESCENT FIX (DESCENT-FIX-REPORT): THE CELL'S MATERIAL TOP IS A TRUE UPPER BOUND. The descent step (9a121126) is reverted; its
    // top, the P17 lifted cell step's topMax (DensityFieldSlice.CellMaterialTopM, the same computation as SampleDome; GPU CloudFieldDome.cginc
    // topMax), stays in the product: above it a clear sample in a lifted segment takes a ball of up to 10 km. Over random rays of the S0 poses
    // (the CPU march, product settings, the game host's vertical map on the home raster) every clear march sample above its cell's topMax is
    // checked:
    //   ALONG THE RAY: every 20 m ahead while the ray stays in the sample's map cell and above topMax (at most EmptyClearMaxM), each point at
    //     its own footprint and the sample's step: density 0;
    //   IN THE CELL: random points of the same bilinear map cell, 0..300 m above topMax, at the sample's footprint and at the largest the
    //     bound claims (w + dw/dt x EmptyClearMaxM), the sample's step: density 0.
    //   Reported only: the same points at twice the sample's step (the bound's band holds for steps up to the sample's own).
    //   BASELINE that must find density (I1 state): points between the types' flat tops and the true top (the vertical map lifts the deck).
    // Two weather states: the painted stub, and an I1 state with the regime's own height law on the body's terrain (RegimeDiagnosis 4.,
    // bases h_E + lerp(land, ocean, water)) and the k20 MCS core of UT 12445200 (ROUND-HOLE-DIAGNOSIS 4: Ns 1 inside 12 km, 0 at 20 km,
    // Ns base h_E + 900 ref m) in a 0.9 low stratiform layer with Cu 0.1. The GPU's I1 readback of that UT is not on disk; this state has its
    // heights exactly and its amounts from the diagnosis' CPU profile.
    [TestClass]
    public class P20TopBoundTests
    {
        private static readonly string[] Views = { "flight_20km", "low_above", "flight_3km", "ground_up", "orbit_slant" };
        private const int RaysPerView = 120;
        private const double CoreX = 32300.0, CoreY = -18200.0;

        private static string F(double v, string f = "0.000") { return v.ToString(f, CultureInfo.InvariantCulture); }

        private static FieldI1Keyframe Keyframe(double ut, SkeletonBody b, PlaceFrame place)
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
                    double rc = Math.Sqrt((x - CoreX) * (x - CoreX) + (y - CoreY) * (y - CoreY));
                    double u = Math.Max(0.0, Math.Min(1.0, (20000.0 - rc) / 8000.0));
                    float ns = (float)(u * u * (3.0 - 2.0 * u));
                    r.Amount[OverlapRule.GCu] = 0.1f;
                    r.BaseM[OverlapRule.GCu] = (float)((hE + RegimeReference.CuBaseLand + (RegimeReference.CuBaseOcean - RegimeReference.CuBaseLand) * water) / b.Sv);
                    r.TopM[OverlapRule.GCu] = r.BaseM[OverlapRule.GCu] + (float)(1000.0 / b.Sv);
                    r.Amount[OverlapRule.GSc] = 0.9f * (1f - ns);
                    r.BaseM[OverlapRule.GSc] = (float)((hE + RegimeReference.ScBaseLand + (RegimeReference.ScBaseOcean - RegimeReference.ScBaseLand) * water) / b.Sv);
                    r.TopM[OverlapRule.GSc] = r.BaseM[OverlapRule.GSc] + (float)(300.0 / b.Sv);
                    r.Amount[OverlapRule.GNs] = ns;
                    r.BaseM[OverlapRule.GNs] = (float)((hE + RegimeReference.NsBaseE) / b.Sv);
                    r.TopM[OverlapRule.GNs] = (float)(RegimeReference.NsTopE / b.Sv);
                    r["total_cover"] = 1f;
                }
                I1Layout.Pack(r, raw, i * I1Layout.StrideBytes);
            }
            return FieldI1Keyframe.FromBytes(raw, ut);
        }

        // The I1 state's map and vertical map as the reader's CPU build wrote them before GPF-1 (FieldI1Reader.Build is gone; this test keeps
        // the twin's material-top bound under I1 bases): per texel of the map's geographic chart about StubPlace the O3 blend of the bracket
        // (FieldI1Reader.Blend): R, G the Cu and deck covers, the vertical map's deltas the I1 bases minus the types' BaseM over the terrain
        // map's h_eff / Delta and blend depth, the light frame weighted by the written covers.
        private static FieldVerticalMap I1Vertical(ReDefinition.Atmospheres.DensityField.Stub.FieldWeatherMap map, FieldVerticalMap terrain, FieldType[] types,
            double radiusM, FieldI1Keyframe a, FieldI1Keyframe b, double weatherUt)
        {
            double dk = b.Ut - a.Ut, alpha = Math.Max(0.0, Math.Min(1.0, (weatherUt - a.Ut) / dk));
            var chart = new PlaceFrame(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, radiusM);
            var vals = FieldVerticalMap.NewValues(map);
            var s = new float[4];
            for (int j = 0; j < map.Ny; j++)
            for (int i = 0; i < map.Nx; i++)
            {
                double lat, lon;
                chart.LatLon(map.OriginXM + (i + 0.5) * map.TexelM, map.OriginYM + (j + 0.5) * map.TexelM, out lat, out lon);
                FieldI1Reader.Blend(a, b, alpha, alpha * dk, (1.0 - alpha) * dk, lat, lon, radiusM, s);
                int k = (j * map.Nx + i) * 4;
                map.Rgba[k] = I1Layout.UNorm8(Math.Max(0f, Math.Min(1f, s[0])));
                map.Rgba[k + 1] = I1Layout.UNorm8(Math.Max(0f, Math.Min(1f, s[1])));
                int v = (j * map.Nx + i) * FieldVerticalMap.Channels;
                vals[v] = s[2] - types[0].BaseM;
                vals[v + 1] = s[3] - types[1].BaseM;
                vals[v + FieldVerticalMap.ChH] = terrain.Value(i, j, FieldVerticalMap.ChH);
                vals[v + FieldVerticalMap.ChD] = terrain.Value(i, j, FieldVerticalMap.ChD);
            }
            return new FieldVerticalMap(map.Nx, map.Ny, map.TexelM, map.OriginXM, map.OriginYM, vals, terrain.BlendDepthM, "I1 state (test)").FrameWith(map);
        }

        [TestMethod]
        public void TheCellsMaterialTopHoldsNoDensityAboveIt()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldVerticalMap before = f.Vertical;
            FieldChainRead weatherBefore = f.Weather;
            float slope0 = f.ClearFootSlope;
            byte[] mapBefore = (byte[])f.Map.Rgba.Clone();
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
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier);
            OccupiedRegion flat = FieldHostFrame.RegionOf(f, place, f.GroundM);
            var fails = new List<string>();
            try
            {
                foreach (string state in new[] { "stub", "I1 UT 12445200 (regime heights, MCS Ns core)" })
                {
                    f.Vertical = terrain;
                    f.SetWeather(null);
                    if (state != "stub")
                    {
                        SkeletonBody body = P19RdfTests.Kerbin().Body;
                        f.Vertical = I1Vertical(f.Map, terrain, f.Types, place.RadiusM, Keyframe(600.0, body, place), Keyframe(1200.0, body, place), 900.0);
                        // GPF-1: the march's lifted segments come from the lift max chain only (the map's lift tiles are gone): the I1
                        // state's chain from its chart (weather and terrain) with the chain's lift, as the game binds it
                        FieldChainRead w = FieldChainRead.FromChart(f.Map, f.Vertical, place, L0Cube.N, f.Types[0].BaseM, f.Types[1].BaseM);
                        f.SetWeather(w);
                        FieldTerrainChain g = FieldTerrainChain.FromChart(f.Vertical, place, w.N, 0f);
                        g.BakeLift(w, FieldTerrainChain.Params(f.Types, f.Vertical.BlendDepthM, f.Vertical.BlendDepthM));
                        w.Ground = g;
                    }
                    var rng = new Random(2026);
                    long stateBaseHits = 0;
                    foreach (string view in Views)
                    {
                        MarchCamera cam = FieldSlicePoses.Pose(view, flat.TopM);
                        MarchConstants k = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, flat, s, f.OverlapLengthM, 0);
                        f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                        long above = 0, rayPts = 0, rayViol = 0, cellPts = 0, cellViol = 0, cellPts2 = 0, cellViol2 = 0, basePts = 0, baseHits = 0;
                        double worst = 0.0;
                        for (int n = 0; n < RaysPerView; n++)
                        {
                            float px = (float)(rng.NextDouble() * cam.Width), py = (float)(rng.NextDouble() * cam.Height), xi = (float)rng.NextDouble();
                            var log = new List<float[]>();
                            FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, new FieldRayMarch.Rule { Log = log }, new FieldRayMarch.Counts());
                            Double3 o = cam.Position, d = cam.Ray(px + 0.5, py + 0.5);
                            float vx = (float)Double3.Dot(d, place.East), vy = (float)Double3.Dot(d, place.North), vz = (float)Double3.Dot(d, place.Up);
                            foreach (float[] e in log)
                            {
                                if (e[2] > 0f) continue;
                                float ts = e[0], dl = e[1];
                                double x, y, z;
                                place.Chart(o + d * ts, out x, out y, out z);
                                float w = FieldRayMarch.Footprint(k, ts);
                                float top = f.CellMaterialTopM((float)x, (float)y, w, dl, vx, vy, vz);
                                if (float.IsNaN(top) || top == float.MinValue || !(z > top)) continue;
                                above++;
                                int i0, j0;
                                f.Map.CellIndex((float)x, (float)y, out i0, out j0);
                                float clr;
                                // along the ray
                                for (float sM = 20f; sM <= DensityFieldSlice.EmptyClearMaxM; sM += 20f)
                                {
                                    double x1, y1, z1;
                                    place.Chart(o + d * (ts + sM), out x1, out y1, out z1);
                                    int i1, j1;
                                    f.Map.CellIndex((float)x1, (float)y1, out i1, out j1);
                                    if (i1 != i0 || j1 != j0 || !(z1 > top)) break;
                                    rayPts++;
                                    float c = f.Sample((float)x1, (float)y1, (float)z1, FieldRayMarch.Footprint(k, ts + sM), dl, vx, vy, vz, 0f, out clr).CVol;
                                    if (c > 0f)
                                    {
                                        rayViol++;
                                        worst = Math.Max(worst, z1 - top);
                                    }
                                }
                                // in the cell
                                for (int q = 0; q < 4; q++)
                                {
                                    float tx = f.Map.OriginXM + (i0 + 0.5f + (float)rng.NextDouble()) * f.Map.TexelM;
                                    float ty = f.Map.OriginYM + (j0 + 0.5f + (float)rng.NextDouble()) * f.Map.TexelM;
                                    float tz = top + (float)(rng.NextDouble() * 300.0);
                                    foreach (float wq in new[] { w, w + f.ClearFootSlope * DensityFieldSlice.EmptyClearMaxM })
                                    {
                                        cellPts++;
                                        if (f.Sample(tx, ty, tz, wq, dl, vx, vy, vz, 0f, out clr).CVol > 0f)
                                        {
                                            cellViol++;
                                            worst = Math.Max(worst, tz - top);
                                        }
                                    }
                                    cellPts2++;
                                    if (f.Sample(tx, ty, tz, w, 2f * dl, vx, vy, vz, 0f, out clr).CVol > 0f) cellViol2++;
                                    // the baseline that must find density: below the true top, above the types' flat tops (the vertical map
                                    // carries the deck up over terrain and the Ns core)
                                    float flatTop = float.MinValue;
                                    foreach (FieldType ft in f.Types) flatTop = Math.Max(flatTop, ft.TopM);
                                    if (top > flatTop + 1f)
                                    {
                                        float bz = flatTop + (float)rng.NextDouble() * (top - flatTop);
                                        basePts++;
                                        if (f.Sample(tx, ty, bz, w, dl, vx, vy, vz, 0f, out clr).CVol > 0f) baseHits++;
                                    }
                                }
                            }
                        }
                        Console.WriteLine(state + " " + view + ": " + RaysPerView + " rays, clear samples above their cell's top " + above + "; along-ray points " + rayPts +
                                          " with density " + rayViol + "; in-cell points " + cellPts + " with density " + cellViol + " (largest height above the top " +
                                          F(worst, "0.0") + " m); reported only, twice the sample's step: " + cellViol2 + " of " + cellPts2 +
                                          "; baseline between the flat type tops and the true top: " + baseHits + " of " + basePts + " with density");
                        stateBaseHits += baseHits;
                        if (rayViol + cellViol > 0) fails.Add(state + " " + view + ": " + (rayViol + cellViol) + " points with density above the top");
                        if (above == 0) fails.Add(state + " " + view + ": no clear sample above its cell's top (nothing checked)");
                    }
                    if (state != "stub" && stateBaseHits == 0) fails.Add(state + ": the baseline (the flat tops) found no density: the check is blind");
                }
            }
            finally
            {
                Buffer.BlockCopy(mapBefore, 0, f.Map.Rgba, 0, mapBefore.Length);
                f.Vertical = before;
                f.SetWeather(weatherBefore);
                f.ClearFootSlope = slope0;
            }
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }
    }
}
