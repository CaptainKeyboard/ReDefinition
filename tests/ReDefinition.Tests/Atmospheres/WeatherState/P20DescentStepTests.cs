using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.DensityField.I1Input;
using ReDefinition.Atmospheres.DensityField.Terrain;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.BodyParameters;
using ReDefinition.Tests.Atmospheres.DensityField;

namespace ReDefinition.Tests.Atmospheres.WeatherState
{
    // S0 P20 R3 THE DESCENT STEP (S0 gate (b), first lever of class "none": L4-3 / FS17 (3), the per-column top bound; FIELD-I1-R3-REPORT 3):
    // above the map cell's highest material top a clear march sample steps along the ray until its tangent can reach that top or it leaves
    // the cell (DensityFieldSlice.SampleDome; GPU CloudFieldDome.cginc). CPU march (FieldRayMarch, the host's product settings and region,
    // the game host's vertical map on the home raster) every 96th internal pixel of the k20 poses, the step OFF and ON:
    //   EXACT: every clear skip of ON checked at 50 m (Rule.CheckSkipStepM) holds no more cloud points than OFF's skips (no new unsafe skip);
    //   COST: the samples per ray (the march segment's cost carrier) OFF -> ON, per pose; never more.
    // Two weather states: the painted stub (Cu west, Sc deck east) and an I1 overcast deck (the reader's map: deck 0.95 with Cu 0.1 over the
    // whole chart, the D-P20-4 state of k20's flight poses).
    [TestClass]
    public class P20DescentStepTests
    {
        private static readonly string[] Views = { "flight_20km", "low_above", "flight_3km", "ground_up", "orbit_slant" };
        private const int Spacing = 96;

        private static string F(double v)
        {
            return v.ToString("0.000", CultureInfo.InvariantCulture);
        }

        private static FieldI1Keyframe Uniform(double ut, float cu, float deck, float cuBase, float deckBase)
        {
            var raw = new byte[I1Layout.KeyframeBytes()];
            for (int i = 0; i < L0Cube.Count; i++)
            {
                var r = new I1Record();
                r.Amount[OverlapRule.GCu] = cu;
                r.BaseM[OverlapRule.GCu] = cuBase;
                r.TopM[OverlapRule.GCu] = cuBase + 300f;
                r.Amount[OverlapRule.GSc] = deck;
                r.BaseM[OverlapRule.GSc] = deckBase;
                r.TopM[OverlapRule.GSc] = deckBase + 90f;
                r["total_cover"] = Math.Min(1f, cu + deck);
                I1Layout.Pack(r, raw, i * I1Layout.StrideBytes);
            }
            return FieldI1Keyframe.FromBytes(raw, ut);
        }

        [TestMethod]
        public void TheDescentStepSkipsNoCloudAndCutsTheFlightSamples()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldVerticalMap before = f.Vertical;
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
            FieldVerticalMap terrain = FieldBuildInputs.Vertical(f, stub, sheet, raster, S0MarchPoses.Place.RadiusM);
            PlaceFrame place = S0MarchPoses.Place;
            MarchSettings s = FieldHostFrame.ProductSettings();
            OccupiedRegion flat = FieldHostFrame.RegionOf(f, place, f.GroundM);
            var fails = new List<string>();
            try
            {
                foreach (string state in new[] { "stub", "I1 overcast deck" })
                {
                    FieldVerticalMap vm = terrain;
                    if (state != "stub")
                    {
                        // the deck type's own flat heights as I1 bases (the reader's offsets 0 over the terrain map's h_eff)
                        FieldI1Keyframe a = Uniform(600.0, 0.1f, 0.95f, f.Types[0].BaseM, f.Types[1].BaseM);
                        FieldI1Keyframe b = Uniform(1200.0, 0.1f, 0.95f, f.Types[0].BaseM, f.Types[1].BaseM);
                        vm = FieldI1Reader.Build(f.Map, terrain, f.Types, f.GroundM, StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, place.RadiusM, a, b, 900.0,
                            f.OverlapLengthM).Vertical;
                    }
                    f.Vertical = vm;
                    foreach (string view in Views)
                    {
                        MarchCamera cam = FieldSlicePoses.Pose(view, flat.TopM);
                        MarchConstants k = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, flat, s, f.OverlapLengthM, 0);
                        f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                        long off = 0, on = 0, offViol = 0, onViol = 0, onChecks = 0, offCap = 0, onCap = 0;
                        int rays = 0, differ = 0;
                        double alphaDiff = 0.0, alphaOff = 0.0, alphaOn = 0.0;
                        for (int py = Spacing / 2; py < cam.Height; py += Spacing)
                        for (int px = Spacing / 2; px < cam.Width; px += Spacing)
                        {
                            float xi = (float)((0.5 + 0.6180339887 * px + 0.7548776662 * py) % 1.0);
                            var cOff = new FieldRayMarch.Counts();
                            var cOn = new FieldRayMarch.Counts();
                            f.DescentStepOn = false;
                            FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, new FieldRayMarch.Rule { CheckSkipStepM = 50f }, cOff);
                            f.DescentStepOn = true;
                            FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, new FieldRayMarch.Rule { CheckSkipStepM = 50f }, cOn);
                            rays++;
                            off += cOff.Samples;
                            on += cOn.Samples;
                            offViol += cOff.SkipViolations;
                            onViol += cOn.SkipViolations;
                            onChecks += cOn.SkipChecks;
                            alphaDiff = Math.Max(alphaDiff, Math.Abs(cOn.Alpha - cOff.Alpha));
                            if (Math.Abs(cOn.Alpha - cOff.Alpha) > 0.1) differ++;
                            alphaOff += cOff.Alpha;
                            alphaOn += cOn.Alpha;
                            offCap += cOff.CapHits;
                            onCap += cOn.CapHits;
                        }
                        double rel = off > 0 ? (double)on / off - 1.0 : 0.0;
                        // one ray's alpha follows its own sample positions (a step moves every later sample; the GPU's STBN jitter averages
                        // them over pixels and frames): the mean over the rays is the picture's measure, the per-ray maximum the noise
                        Console.WriteLine(state + " " + view + ": " + rays + " rays; samples per ray OFF " + F((double)off / rays) + ", ON " + F((double)on / rays) + " (" +
                                          (100.0 * rel).ToString("+0.0;-0.0", CultureInfo.InvariantCulture) + " %); skips checked at 50 m " + onChecks +
                                          ", with cloud inside ON " + onViol + " / OFF " + offViol + "; mean alpha OFF " + F(alphaOff / rays) + ", ON " + F(alphaOn / rays) +
                                          "; rays with |alpha ON - OFF| > 0.1: " + differ + " (max " + F(alphaDiff) + "); sample-cap hits OFF " + offCap + ", ON " + onCap);
                        if (onViol > offViol) fails.Add(state + " " + view + ": unsafe skips " + onViol + " > " + offViol);
                        if (on > off) fails.Add(state + " " + view + ": more samples " + on + " > " + off);
                    }
                }
            }
            finally
            {
                Buffer.BlockCopy(mapBefore, 0, f.Map.Rgba, 0, mapBefore.Length);
                f.Vertical = before;
                f.DescentStepOn = true;
                f.ClearFootSlope = slope0;
            }
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }
    }
}
