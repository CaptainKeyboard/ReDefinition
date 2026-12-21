using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Tests.Atmospheres.BodyParameters;
using ReDefinition.Tests.Atmospheres.DensityField;

namespace ReDefinition.Tests.Atmospheres.WeatherState
{
    // GPF-1 (GPF-1-CODE-CHECK F2 / F9; P17MarchCountTests ported from the lift tiles to the terrain chain + lift max chain): the game's
    // terrain chain (FieldTerrainChain.FromRasters on the home raster) and its lift pass with the GAME's H_b range (FieldTerrainChain.HbRange,
    // as S0FieldHost.RunTerrainChain) over the chain weather of the stub's chart:
    //   (1) D-GF-29: the largest lift never exceeds what the weather and the terrain allow - max_t(hi_t - top_t) + the largest delta + the
    //       largest Delta, padded (k20 59fcaa5f's uncapped terrain factor gave 31.8 km);
    //   (2) P17-CHECK C1's bar on the CPU march (FieldRayMarch, the host's product settings and region) per view, every 96th pixel: rays whose
    //       segment the lift walk leaves as the flat shell's ("sea rays") march within 2 % of the samples without terrain (OFF: no vertical
    //       map, no terrain chain), and the terrain adds no unsafe clear skip (checked at 50 m).
    [TestClass]
    public class GpfLiftMarchCountTests
    {
        private static readonly string[] Views = { "ground_up", "flight_3km", "flight_20km", "orbit_nadir", "orbit_slant", "limb" };
        private const int Spacing = 96;

        private static string F(double v) { return v.ToString("0.000", CultureInfo.InvariantCulture); }

        private static DensityFieldSlice Field(out FieldTerrainChain g, out FieldTerrainChain.LiftParams p)
        {
            return BuildField(out g, out p);
        }

        // the field with the game's terrain chain and lift pass (GfBlocksLightFrameTests' too)
        internal static DensityFieldSlice BuildField(out FieldTerrainChain g, out FieldTerrainChain.LiftParams p)
        {
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, ScaleSheet.ProductVariant);
            TerrainRaster raster = P11TerrainRasterTests.HomeRaster();
            raster.Derive(sheet);
            StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(new[]
            {
                240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
            }).ColumnAt(StubPlace.LatitudeDeg));
            DensityFieldSlice f = DensityFieldSlice.Build(stub);
            f.Vertical = FieldBuildInputs.Vertical(f, stub, sheet, raster, S0MarchPoses.Place.RadiusM);
            f.SetWeather(FieldChainRead.FromChart(f.Map, f.Vertical, S0MarchPoses.Place, L0Cube.N, f.Types[0].BaseM, f.Types[1].BaseM));
            g = FieldTerrainChain.FromRasters(f.Weather.N, raster.Heights, raster.HEff, raster.Ocean);
            float hMin = float.MaxValue;
            foreach (float v in raster.HEff) hMin = Math.Min(hMin, v);
            float lo, hi;
            FieldTerrainChain.HbRange(f.Types, hMin, sheet.Sv, out lo, out hi);
            p = FieldTerrainChain.Params(f.Types, lo, hi);
            g.BakeLift(f.Weather, p);
            Console.WriteLine("H_b range " + F(lo) + " .. " + F(hi) + " m, largest lift " + F(g.LiftMaxM) + " m");
            return f;
        }

        [TestMethod]
        public void TheLargestLiftStaysWithinTheWeatherAndTheTerrain()
        {
            FieldTerrainChain g;
            FieldTerrainChain.LiftParams p;
            DensityFieldSlice f = Field(out g, out p);
            FieldChainRead w = f.Weather;
            float dMax = float.NegativeInfinity, dlMax = 0f;
            ushort[] c = w.Cover[0], h = w.Height[0], t = g.Terrain[0];
            for (int k = 0; k < c.Length / 4; k++)
            {
                float c0 = HalfPrecision.FromBits(c[4 * k]), c1 = HalfPrecision.FromBits(c[4 * k + 1]);
                if (c0 > 0f) dMax = Math.Max(dMax, HalfPrecision.FromBits(h[4 * k]) / c0 - p.Base0);
                if (c1 > 0f) dMax = Math.Max(dMax, HalfPrecision.FromBits(h[4 * k + 1]) / c1 - p.Base1);
                dlMax = Math.Max(dlMax, HalfPrecision.FromBits(t[2 * k + 1]));
            }
            float bound = (Math.Max(p.Hi0 - p.Top0, p.Hi1 - p.Top1) + Math.Max(0f, dMax) + dlMax) * FieldTerrainChain.LiftPad + FieldTerrainChain.LiftPadM;
            Console.WriteLine("largest delta " + F(dMax) + " m, largest Delta " + F(dlMax) + " m, bound " + F(bound) + " m, lift " + F(g.LiftMaxM) + " m");
            Assert.IsTrue(g.LiftMaxM > 0f, "the home raster lifts something");
            // the half store rounds the bound's terms (relative 2^-11)
            Assert.IsTrue(g.LiftMaxM <= bound * 1.001f + 1f, "the largest lift " + g.LiftMaxM + " m beyond the weather and terrain bound " + bound + " m");
        }

        [TestMethod]
        public void TheTerrainChainKeepsTheSeaViewsMarchAsBefore()
        {
            FieldTerrainChain g;
            FieldTerrainChain.LiftParams p;
            DensityFieldSlice f = Field(out g, out p);
            FieldChainRead w = f.Weather;
            var vm = f.Vertical;
            PlaceFrame place = S0MarchPoses.Place;
            MarchSettings s = FieldHostFrame.ProductSettings(FieldHostFrame.ReferenceTier);
            OccupiedRegion flat = FieldHostFrame.RegionOf(f, place, f.GroundM);
            var fails = new List<string>();
            long skipViolations = 0, offViolations = 0;
            try
            {
                foreach (string view in Views)
                {
                    MarchCamera cam = FieldSlicePoses.Pose(view, flat.TopM);
                    MarchConstants k = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, flat, s, f.OverlapLengthM, 0);
                    long off = 0, on = 0, seaOff = 0, seaOn = 0;
                    int rays = 0, seaRays = 0;
                    for (int py = Spacing / 2; py < cam.Height; py += Spacing)
                    for (int px = Spacing / 2; px < cam.Width; px += Spacing)
                    {
                        float xi = (float)((0.5 + 0.6180339887 * px + 0.7548776662 * py) % 1.0);
                        var cOff = new FieldRayMarch.Counts();
                        var cOn = new FieldRayMarch.Counts();
                        f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                        f.Vertical = null;
                        w.Ground = null;
                        FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, new FieldRayMarch.Rule { CheckSkipStepM = 50f }, cOff);
                        offViolations += cOff.SkipViolations;
                        f.Vertical = vm;
                        w.Ground = g;
                        FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, new FieldRayMarch.Rule { CheckSkipStepM = 50f }, cOn);
                        skipViolations += cOn.SkipViolations;
                        rays++;
                        off += cOff.Samples;
                        on += cOn.Samples;
                        // a sea ray: the lift walk leaves its segment as the flat shell's
                        Double3 o = cam.Position, d = cam.Ray(px + 0.5, py + 0.5);
                        double a0, a1;
                        bool hit = SphereRoots(o, d, k.ShellR[0], out a0, out a1);
                        double e0 = a0, e1 = a1;
                        bool has = FieldRayMarch.ShellLift(f, place, o, d, k.ShellR[0], hit, ref e0, ref e1, k);
                        if (has == hit && e0 == a0 && e1 == a1)
                        {
                            seaRays++;
                            seaOff += cOff.Samples;
                            seaOn += cOn.Samples;
                        }
                    }
                    double rel = off > 0 ? (double)on / off - 1.0 : 0.0, relSea = seaOff > 0 ? (double)seaOn / seaOff - 1.0 : 0.0;
                    Console.WriteLine(view + ": " + rays + " rays; samples per ray OFF " + F((double)off / rays) + ", ON " + F((double)on / rays) + " ("
                                      + (100.0 * rel).ToString("+0.0;-0.0", CultureInfo.InvariantCulture) + " %); sea rays " + seaRays + " ("
                                      + (100.0 * relSea).ToString("+0.00;-0.00", CultureInfo.InvariantCulture) + " %)");
                    if (Math.Abs(relSea) > 0.02) fails.Add(view + " sea rays " + relSea);
                }
            }
            finally
            {
                f.Vertical = vm;
                w.Ground = g;
            }
            Console.WriteLine("clear skips with cloud inside (50 m): ON " + skipViolations + ", OFF " + offViolations);
            Assert.IsTrue(skipViolations <= offViolations, "the terrain adds no unsafe skip: " + skipViolations + " vs " + offViolations);
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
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
