using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // FS13 CPU-TWIN PICTURES AND MAPS (S0-PLAN FS13; no GPU run). Renders through Fs12Explore.Render (the product loop, the CPU light) into
    // FS12_OUT, plus per render <tag>.dist.f32 (the pixel ray's distance to the Cu layer's middle height, m; 0 = no hit: the metres per
    // pixel for the autocorrelation, dist x fovY / H) and chart-plane maps (<tag>.map.f32 + .txt: nx ny spacing_m):
    //   colmap: the Cu column optical depth at a 1 m footprint over a square (the billow lattice in metres);
    //   footmap: the footprint field's blended, normalised g read (Foot.Read at lod 0, the type's frame) over a large square (the tile's
    //            repetition in metres).
    // Environment: FS12_OUT (folder), FS13_FIELD (wh = the W-h s_v 3.0 sheet; wv35, wv20 = W-v at s_v 3.5 / 2.0; prod = the product sheet),
    // FS13_VARIANTS (comma list of prod, bneut, fref), FS13_VIEWS (comma list of view:x0:y0:w:h), FS13_TAG (prefix).
    [TestClass]
    public class Fs13Explore
    {
        private static readonly Dictionary<string, DensityFieldSlice> Fields = new Dictionary<string, DensityFieldSlice>();

        internal static ScaleSheet Sheet(string name)
        {
            switch (name)
            {
                case "wh": return HomeSheet(VerticalScaleVariant.WidthHorizontalSv30);
                case "wv35": return HomeSheet(VerticalScaleVariant.WidthVerticalSv35);
                case "wv20": return HomeSheet(VerticalScaleVariant.WidthVerticalSv20);
                case "prod": return HomeSheet(ScaleSheet.ProductVariant);
                default: throw new ArgumentException(name);
            }
        }

        internal static ScaleSheet HomeSheet(VerticalScaleVariant v)
        {
            return ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, v);
        }

        private static readonly double[] HomeSurfaceK =
        {
            240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
            305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
        };

        internal static StubI1 Stub(ScaleSheet sheet)
        {
            return StubI1.Paint(sheet, new SurfaceTemperatureProfile(HomeSurfaceK).ColumnAt(StubPlace.LatitudeDeg));
        }

        // The field of a sheet; "fref": the same sheet with a 4 x longer footprint tile at 4 x the size (the same texel: a reference without
        // repetition inside any S0 view up to orbit_slant's centre), the threshold calibration copied from the field of the sheet (the same
        // spectrum and moments, so the same calibration up to sampling noise).
        // Variants: prod (as built), bneut (prod with BillowNeutral), fref (above), untiled (the billow volume without the FS13 tiling: the
        // FS12 reads, its own calibration), untiled_fref (untiled with the long footprint tile, the calibration copied from untiled).
        internal static DensityFieldSlice Field(string sheetName, string variant)
        {
            bool untiled = variant.StartsWith("untiled", StringComparison.Ordinal), fref = variant.EndsWith("fref", StringComparison.Ordinal);
            string key = sheetName + "/" + (untiled ? "untiled" : "tiled") + (fref ? "/fref" : "");
            DensityFieldSlice f;
            if (Fields.TryGetValue(key, out f)) return f;
            StubI1 stub = Stub(Sheet(sheetName));
            Action<DensityFieldSlice> cfg = null;
            if (untiled) cfg = g => g.Billow = BillowVolume.Bake(BillowVolume.DefaultSize, BillowVolume.Seed, false);
            if (fref)
            {
                DensityFieldSlice p = Field(sheetName, untiled ? "untiled" : "prod");
                f = DensityFieldSlice.Build(stub, calibrateCover: false, configure: cfg, footSize: 4 * FootprintField.DefaultSize, footPeriodScale: 4.0);
                for (int i = 0; i < f.Types.Length; i++)
                    f.Types[i].ThresholdCover = (float[])p.Types[i].ThresholdCover.Clone();
            }
            else f = DensityFieldSlice.Build(stub, configure: cfg);
            Fields[key] = f;
            return f;
        }

        private static string Env(string name, string fallback)
        {
            string v = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrEmpty(v) ? fallback : v;
        }

        // The distance of each crop pixel's centre ray to the sphere at the Cu layer's middle height (0 when it misses or the camera is
        // inside that height and the ray points away).
        internal static void WriteDistance(string path, DensityFieldSlice f, string view, int x0, int y0, int w, int h)
        {
            OccupiedRegion region = Fs11Explore.Region(f);
            MarchCamera c0 = double.IsNaN(Fs12Explore.PoseSv) ? FieldSlicePoses.Pose(view, region.TopM) : FieldSlicePoses.Pose(view, region.TopM, Fs12Explore.PoseSv);
            var cam = new MarchCamera(c0.Position, c0.Forward, c0.Up, S0MarchPoses.FovYDeg, Fs11Explore.W, Fs11Explore.H);
            PlaceFrame place = S0MarchPoses.Place;
            double rMid = place.RadiusM + 0.5 * (f.Types[0].BaseM + f.Types[0].TopM);
            Double3 centre = place.Point(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, 0.0) - place.Up * place.RadiusM;
            var d = new float[w * h];
            for (int r = 0; r < h; r++)
            {
                int py = Fs11Explore.H - 1 - (y0 + r);
                for (int c = 0; c < w; c++)
                {
                    Double3 o = cam.Position - centre, v = cam.Ray(x0 + c + 0.5, py + 0.5);
                    double b = Double3.Dot(o, v), cc = Double3.Dot(o, o) - rMid * rMid, disc = b * b - cc;
                    double t = 0.0;
                    if (disc >= 0.0)
                    {
                        double s = Math.Sqrt(disc), t0 = -b - s, t1 = -b + s;
                        t = t0 > 0.0 ? t0 : (t1 > 0.0 ? t1 : 0.0);
                    }
                    d[r * w + c] = (float)t;
                }
            }
            Fs11Explore.Write(path, d);
        }

        private static void WriteMap(string tag, float[] v, int n, float spacing, string note)
        {
            string o = Fs12Explore.Out;
            Fs11Explore.Write(Path.Combine(o, tag + ".map.f32"), v);
            File.WriteAllText(Path.Combine(o, tag + ".map.txt"), string.Format(CultureInfo.InvariantCulture, "{0} {0} {1} {2}\n", n, spacing, note));
        }

        // The Cu column optical depth (1 m footprint, nz levels through the Cu layer) on an n x n grid of the given spacing at (x0, y0).
        internal static void ColumnMap(string tag, DensityFieldSlice f, float x0, float y0, int n, float spacing, int nz = 40)
        {
            FieldType cu = f.Types[0];
            float zb = cu.BaseM - DensityFieldSlice.LumpClamp * cu.BaseLumpM, zt = cu.TopM, dz = (zt - zb) / nz;
            var v = new float[n * n];
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    float tau = 0f, clr;
                    for (int k = 0; k < nz; k++)
                    {
                        ReDefinition.Atmospheres.MarchLibrary.CoverageSample s = f.Sample(x0 + i * spacing, y0 + j * spacing, zb + (k + 0.5f) * dz, 1f, 0f,
                            0f, 0f, 1f, 0f, out clr);
                        tau += s.CVol * s.K * dz;
                    }
                    v[(n - 1 - j) * n + i] = tau;
                }
            WriteMap(tag, v, n, spacing, "colmap x0 " + x0 + " y0 " + y0);
        }

        // The footprint read (type Cu's frame: rotation, FootScale and offset as SampleDome) on an n x n grid.
        internal static void FootMap(string tag, DensityFieldSlice f, float x0, float y0, int n, float spacing)
        {
            var v = new float[n * n];
            var o4 = new float[4];
            for (int j = 0; j < n; j++)
                for (int i = 0; i < n; i++)
                {
                    f.FootAtLod(f.Types[0], x0 + i * spacing, y0 + j * spacing, 0f, o4);
                    v[(n - 1 - j) * n + i] = o4[0];
                }
            WriteMap(tag, v, n, spacing, "footmap x0 " + x0 + " y0 " + y0);
        }

        // FS13 (3) cover and count per field: Fs12Explore.StudyLine (layers, near bodies' height / width, bodies per km2, section cover) per
        // field of FS13_FIELDS (sheet/variant pairs, e.g. wh/untiled,prod/prod,wv20/prod) into <FS13_TAG>_study.txt.
        [TestMethod, TestCategory("Explore")]
        public void ExploreStudyLines()
        {
            var lines = new List<string>();
            foreach (string fv in Env("FS13_FIELDS", "wh/untiled,prod/prod,wv20/prod").Split(','))
            {
                string[] p = fv.Split('/');
                DensityFieldSlice f = Field(p[0], p[1]);
                lines.Add(Fs12Explore.StudyLine(fv + " (s_v " + Sheet(p[0]).Sv.ToString(CultureInfo.InvariantCulture) + ", " + Sheet(p[0]).Width + ")", f) +
                          string.Format(CultureInfo.InvariantCulture, " Cu period {0:0.0} m, billow period Cu {1:0.0} m Sc {2:0.0} m, rim max {3:0} m, band {4:0.00} m,"
                                                                      + " light voxel {5:0.00} m, reuse {6:0.00} m",
                              f.Foot.PeriodM, f.Types[0].BillowPeriodM, f.Types[1].BillowPeriodM, f.Types[0].RimMaxM, f.Types[0].BandM,
                              FieldLightVolume.VoxelM0, FieldLight.ReuseM));
                Console.WriteLine(lines[lines.Count - 1]);
                File.WriteAllLines(Path.Combine(Fs12Explore.Out, Env("FS13_TAG", "s") + "_study.txt"), lines);
            }
        }

        // FS13 (5) THE TAP REGRESSIONS on the product field: per crop (FS13_TAPCROPS view:x0:y0:w:h) the laws of FS13_TAPLAWS:
        //   b3s   the built 3 fixed points, single frame;  b3m the same, 16-frame mean (the GPU's mean16);
        //   j3m / j2m / j1m   n stratified jittered points (FieldLight.TapJitterOn, TapPoints n), 16-frame mean;
        //   ref   THE LIGHT REFERENCE: 4 x 4 rays per pixel at a quarter footprint (Render ss 4), each J with the fine law (16 point taps at the
        //         sub-pixel footprint along the path, Fs12Explore.TapLaw.Fine): the pixel's footprint average of a fine light.
        [TestMethod, TestCategory("Explore")]
        public void ExploreTaps()
        {
            DensityFieldSlice f = Field(Env("FS13_FIELD", "prod"), "prod");
            string tag = Env("FS13_TAG", "t0");
            string[] crops = Env("FS13_TAPCROPS", "ground_up:600:900:240:180,ground_up_deck:560:880:240:200,low_above:720:150:240:150").Split(',');
            string[] laws = Env("FS13_TAPLAWS", "b3s,b3m,j3m,j2m,ref").Split(',');
            int keepN = FieldLight.TapPoints;
            bool keepJ = FieldLight.TapJitterOn;
            Fs12Explore.PoseSv = Sheet(Env("FS13_FIELD", "prod")).Sv;
            try
            {
                foreach (string cs in crops)
                {
                    string[] p = cs.Split(':');
                    int x0 = int.Parse(p[1]), y0 = int.Parse(p[2]), w = int.Parse(p[3]), h = int.Parse(p[4]);
                    foreach (string law in laws)
                    {
                        // b3r: the built law (3 fixed points) at the reference's 4 x 4 rays (separates the march's footprint from the tap law);
                        // fine1: the fine law at one ray per pixel (FS12's fine reference)
                        FieldLight.TapPoints = law == "ref" || law == "fine1" || law.StartsWith("b", StringComparison.Ordinal) ? keepN : law[1] - '0';
                        FieldLight.TapJitterOn = law.StartsWith("j", StringComparison.Ordinal);
                        string t = tag + "_" + p[0] + "_" + law;
                        if (law == "b3r") Fs12Explore.Render(t, f, p[0], x0, y0, w, h, 1, true, 4);
                        else if (law == "ref" || law == "fine1")
                        {
                            Fs12Explore.TapLaw keep = Fs12Explore.Law;
                            Fs12Explore.Law = Fs12Explore.TapLaw.Fine;
                            try
                            {
                                Fs12Explore.Render(t, f, p[0], x0, y0, w, h, 1, true, law == "ref" ? 4 : 1);
                            }
                            finally
                            {
                                Fs12Explore.Law = keep;
                            }
                        }
                        else Fs12Explore.Render(t, f, p[0], x0, y0, w, h, law.EndsWith("m", StringComparison.Ordinal) ? 16 : 1);
                    }
                }
            }
            finally
            {
                FieldLight.TapPoints = keepN;
                FieldLight.TapJitterOn = keepJ;
                Fs12Explore.PoseSv = double.NaN;
            }
        }

        // FS13 review: re-pick ground_up (Cu overhead in the centre crop again) and near_side (FS12 (6)'s whole-image clear check at the
        // product's s_v) on the product field. ground_up: along y = -2 km (then -1.5 / -2.5 km) from x = 0 in 250 m steps both ways, the first
        // position whose centre crop (960 x 540, every 24th pixel) has >= 40 % of its rays in cloud within 2 km. near_side: FS12's search
        // (height LayerPoseHeightM(250), heading 90, pitch 0; every 16th then every 2nd pixel, nothing within 150 m).
        [TestMethod, TestCategory("Explore")]
        public void ExplorePoses()
        {
            DensityFieldSlice f = Field("prod", "prod");
            double sv = Sheet("prod").Sv;
            var lines = new List<string>();
            bool found = false;
            foreach (double y in new[] { -2000.0, -1500.0, -2500.0 })
            {
                for (int s = 0; s <= 40 && !found; s++)
                {
                    double x = (s % 2 == 0 ? 1 : -1) * 250.0 * ((s + 1) / 2);
                    MarchCamera cam = Fs12Explore.LocalCamera(x, y, 2.0, 30.0, 30.0);
                    int hits = 0, rays = 0;
                    PlaceFrame place = S0MarchPoses.Place;
                    for (int py = 270; py < 810; py += 24)
                        for (int px = 480; px < 1440; px += 24)
                        {
                            rays++;
                            Double3 o = cam.Position, d = cam.Ray(px + 0.5, py + 0.5);
                            for (double t = 20.0; t <= 2000.0; t += 4.0)
                            {
                                double cx, cy, cz;
                                place.Chart(o + d * t, out cx, out cy, out cz);
                                float clr;
                                if (f.Sample((float)cx, (float)cy, (float)cz, (float)(t * cam.FovYRad / Fs11Explore.H), 2f, 0f, 0f, 1f, 0f, out clr).CVol > 0.5f)
                                {
                                    hits++;
                                    break;
                                }
                            }
                        }
                    if (hits >= 0.4 * rays)
                    {
                        lines.Add(string.Format(CultureInfo.InvariantCulture, "ground_up: ({0}, {1}) m, centre-crop rays in cloud {2} / {3}", x, y, hits, rays));
                        found = true;
                    }
                }
                if (found) break;
            }
            if (!found) lines.Add("ground_up: no position found");
            double alt = FieldSlicePoses.LayerPoseHeightM(250.0, sv);
            double nearest;
            bool clear = false;
            foreach (double y in new[] { 6000.0, 5600.0, 6400.0, 5200.0, 6800.0 })
            {
                for (double x = -2700.0; x >= -9000.0 && !clear; x -= 200.0)
                {
                    MarchCamera cam = Fs12Explore.LocalCamera(x, y, alt, 90.0, 0.0);
                    if (Fs12Explore.NearCloudRays(f, cam, 16, 150f, out nearest) > 0) continue;
                    if (Fs12Explore.NearCloudRays(f, cam, 2, 150f, out nearest) > 0) continue;
                    int h300 = Fs12Explore.NearCloudRays(f, cam, 4, 300f, out nearest);
                    lines.Add(string.Format(CultureInfo.InvariantCulture, "near_side: ({0}, {1}) m at {2:0} m clear within 150 m (every 2nd px); within 300 m {3} rays (every 4th px)",
                        x, y, alt, h300));
                    clear = true;
                }
                if (clear) break;
            }
            if (!clear) lines.Add("near_side: no clear position");
            foreach (string l in lines) Console.WriteLine(l);
            File.WriteAllLines(Path.Combine(Fs12Explore.Out, "poses.txt"), lines);
        }

        [TestMethod, TestCategory("Explore")]
        public void ExploreRepeat()
        {
            string sheet = Env("FS13_FIELD", "wh"), tag = Env("FS13_TAG", "r0");
            DensityFieldSlice.BandFromDepth = Env("FS13_OLDBAND", "0") != "1";
            string[] variants = Env("FS13_VARIANTS", "prod,bneut,fref").Split(',');
            string[] views = Env("FS13_VIEWS", "ground_up_high:480:540:960:540,ground_up_deck:480:540:960:540,flight_3km:480:540:960:540," +
                                                "orbit_slant:480:270:960:540").Split(',');
            bool maps = Env("FS13_MAPS", "1") == "1";
            Fs12Explore.PoseSv = Sheet(sheet).Sv;
            foreach (string variant in variants)
            {
                DensityFieldSlice f = Field(sheet, variant);
                f.BillowNeutral = variant.Contains("bneut");
                f.BillowTiledOctaves = int.Parse(Env("FS13_TILED", f.BillowTiledOctaves.ToString(CultureInfo.InvariantCulture)));
                f.Billow.TiledReads = f.Billow.TiledCalls = 0;
                try
                {
                    Fs12Explore.PoseSv = Sheet(sheet).Sv;
                    if (maps)
                    {
                        ColumnMap(tag + "_" + sheet + "_" + variant + "_colmap", f, 3000f, 5000f, 512, 4f);
                        FootMap(tag + "_" + sheet + "_" + variant + "_footmap", f, -30000f, -30000f, 1024, 60f);
                    }
                    foreach (string vs in views)
                    {
                        string[] p = vs.Split(':');
                        int x0 = int.Parse(p[1]), y0 = int.Parse(p[2]), w = int.Parse(p[3]), h = int.Parse(p[4]);
                        string t = tag + "_" + sheet + "_" + variant + "_" + p[0];
                        long r0 = f.Billow.TiledReads, c0 = f.Billow.TiledCalls;
                        // FS13 review 2 stripe variants: "flat" = the flat J (no light), "near" = the far rule off (beta 0)
                        if (variant.Contains("near")) f.FarWeightOverride = 0f;
                        try
                        {
                            Fs12Explore.Render(t, f, p[0], x0, y0, w, h, 1, !variant.Contains("flat"));
                        }
                        finally
                        {
                            f.FarWeightOverride = float.NaN;
                        }
                        WriteDistance(Path.Combine(Fs12Explore.Out, t + ".dist.f32"), f, p[0], x0, y0, w, h);
                        File.AppendAllText(Path.Combine(Fs12Explore.Out, t + ".txt"), string.Format(CultureInfo.InvariantCulture,
                            "billow_calls {0} billow_reads {1} reads_per_call {2:0.000}\n", f.Billow.TiledCalls - c0, f.Billow.TiledReads - r0,
                            (f.Billow.TiledReads - r0) / (double)Math.Max(1, f.Billow.TiledCalls - c0)));
                    }
                }
                finally
                {
                    f.BillowNeutral = false;
                    Fs12Explore.PoseSv = double.NaN;
                }
            }
        }
    }
}
