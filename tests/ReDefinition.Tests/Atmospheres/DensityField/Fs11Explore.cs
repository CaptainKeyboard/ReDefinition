using System;
using System.Collections.Generic;
using System.Diagnostics;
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
    // FS11 (A) CPU-TWIN PICTURES (S0-PLAN FS11; no GPU run). The CPU march of the product loop (FieldRayMarch: the scene's product settings,
    // the STBN slice and the Halton jitter of FieldScene's frame s, J from the CPU light: the cascaded volume laid about the camera's chart
    // point, the near tap, FieldLight.Sources, J reused within max(ReuseM, 2 w_F)) over a crop of the scene's 1920 x 1080 view, written as
    // raw float32 rows (top row first, as the scene's PNG) to FS11_OUT: <tag>.alpha.f32 (mean alpha), <tag>.lum.f32 (mean L, grey G channel,
    // premultiplied), <tag>.disp.f32 (mean display value a (L / a)^(1 / 2.2), the scene's stand-in conversion), <tag>.txt (size, frames,
    // samples per ray, seconds). tools-free: the PNGs are made by the FS11 report's Python script. Term pictures at orbit_nadir (FarTerms):
    // per pixel at the Cu genus's mid-layer point of the nadir ray, the box mean g_w of the footprint read, the far share at that height and
    // the footprint lod.
    // Needs FS11_OUT (a folder); without it the tests return inconclusive.
    [TestClass]
    public class Fs11Explore
    {
        internal const int W = 1920, H = 1080, DisplayH = 1080;
        // the scene's light (FieldScene SunColour.g, Ambient.g; exposure 1)
        private const float SunE = (float)Math.PI * 0.97f, SkyA = 0.30f;

        private static SpatioTemporalBlueNoise stbn;
        // the (b) candidate in the CPU light (Light): the near tap at max(w_F, ln / 2) (FS11's FieldLight.SunTau); TapAtWF: the FS10 tap at w_F
        // (the before pictures); both false: FieldLight.SunTau as built
        internal static bool TapHalfLength, TapAtWF;
        private static DensityFieldSlice fs5;

        internal static string Out
        {
            get
            {
                string o = Environment.GetEnvironmentVariable("FS11_OUT");
                if (string.IsNullOrEmpty(o)) Assert.Inconclusive("FS11_OUT not set");
                Directory.CreateDirectory(o);
                return o;
            }
        }

        internal static SpatioTemporalBlueNoise Stbn
        {
            get
            {
                // FieldScene's STBN (seed 1)
                if (stbn == null)
                    stbn = SpatioTemporalBlueNoise.Generate(SpatioTemporalBlueNoise.DefaultSize, SpatioTemporalBlueNoise.DefaultSlices,
                        SpatioTemporalBlueNoise.DefaultSigmaS, SpatioTemporalBlueNoise.DefaultSigmaT, 1);
                return stbn;
            }
        }

        // The knob fs5form's field as the scene builds it (DensityFieldSlice.Build(stub, configure: HeapProfileForm = true)).
        internal static DensityFieldSlice Fs5FormField
        {
            get
            {
                if (fs5 == null)
                {
                    ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, VerticalScaleVariant.WidthHorizontalSv30);
                    double[] k =
                    {
                        240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                        305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
                    };
                    StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(k).ColumnAt(StubPlace.LatitudeDeg));
                    fs5 = DensityFieldSlice.Build(stub, configure: f => f.HeapProfileForm = true);
                }
                return fs5;
            }
        }

        private static DensityFieldSlice fs10;

        // The FS10 state of the product (the far read at w: FarNyquist 0, its own threshold calibration) for the before pictures.
        internal static DensityFieldSlice Fs10StateField
        {
            get
            {
                if (fs10 == null)
                {
                    ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242, VerticalScaleVariant.WidthHorizontalSv30);
                    double[] k =
                    {
                        240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                        305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
                    };
                    StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(k).ColumnAt(StubPlace.LatitudeDeg));
                    fs10 = DensityFieldSlice.Build(stub, configure: f => f.FarNyquist = 0f);
                }
                return fs10;
            }
        }

        // FS18 measurement: the march's N_max (the product's 256; the reference cell's 2048 for the floor check)
        internal static float NMax = 256f;

        internal static MarchSettings Settings()
        {
            // FieldScene.Fs3Settings (FS18: the clear floor and the early termination from FieldCost)
            return new MarchSettings { MinStepM = 1.5f, ClearFloorM = FieldCost.ClearFloorM, CapSamples = 8f, NMax = NMax, Requeries = 1f, TMin = FieldCost.TMin };
        }

        internal static OccupiedRegion Region(DensityFieldSlice f)
        {
            PlaceFrame p = S0MarchPoses.Place;
            double bottom = Math.Min(f.Types[0].BaseM, f.Types[1].BaseM), top = Math.Max(f.Types[0].TopM, f.Types[1].TopM);
            return new OccupiedRegion(bottom, top, p.Point(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, 0.5 * (bottom + top)),
                Math.Sqrt(2.0) * 0.5 * f.Map.Nx * f.Map.TexelM, f.GroundM);
        }

        internal static MarchCamera Camera(string view, double top)
        {
            MarchCamera c = FieldSlicePoses.Pose(view, top);
            return new MarchCamera(c.Position, c.Forward, c.Up, S0MarchPoses.FovYDeg, W, H);
        }

        private static float Halton(int i, int b)
        {
            float f = 1f, r = 0f;
            while (i > 0)
            {
                f /= b;
                r += f * (i % b);
                i /= b;
            }
            return r;
        }

        // The CPU light J at a sample (grey, the G channel) with the volume laid about (cx, cy) for the scene's sun.
        // tapOff: no near tap (tau_s = up at the sample itself, the cascade alone; a term picture). first: [0] the level, [1] tau_s and [2] the
        // height of the pixel's first computed J (set where [0] < 0; the caller resets it per pixel).
        internal static Func<float, float, float, float, float, float, float, float> Light(DensityFieldSlice f, float cx, float cy, bool tapOff = false,
            float[] first = null)
        {
            float sx, sy, sz;
            FieldSlicePoses.SunLocal(out sx, out sy, out sz);
            float zb, zt;
            FieldLightVolume.ShellRange(f, out zb, out zt);
            var v = new FieldLightVolume(cx, cy, zb, zt, sx, sy, sz);
            FieldLight.Extinction ext = FieldLight.FieldExtinction(f);
            var memo = new Dictionary<long, float[]>();
            Func<int, int, int, int, float[]> stored = (c, i, j, k) =>
            {
                long key = (((long)c * FieldLightVolume.GridN + i) * FieldLightVolume.GridN + j) * FieldLightVolume.GridNz + k;
                float[] val;
                if (!memo.TryGetValue(key, out val))
                {
                    float up, down;
                    v.FillTau(c, i, j, k, ext, out up, out down);
                    val = new[] { FieldLightVolume.Encode(up), FieldLightVolume.Encode(down) };
                    memo[key] = val;
                }
                return val;
            };
            FieldLight.Cover cover = FieldLight.FieldCover(f);
            return (x, y, z, wF, vx, vy, vz) =>
            {
                float tauC, level, tauS;
                int taps, fetches;
                if (tapOff)
                {
                    level = v.Level(x, y, wF);
                    float up, down;
                    v.Read(x, y, z, level, stored, out up, out down, out fetches);
                    tauS = up;
                    tauC = up + down;
                }
                else if (TapAtWF || TapHalfLength)
                {
                    // the FS10 tap at w_F (TapAtWF) or the candidate at max(w_F, ln / 2) (the fill's tap rule: a tap stands for its whole length)
                    float ln = FieldLight.NearLength(v, x, y, z, wF), tauN = 0f;
                    if (ln > 0f)
                    {
                        float kk, beta;
                        float c = cover(x + v.LightX * 0.5f * ln, y + v.LightY * 0.5f * ln, z + v.LightZ * 0.5f * ln, TapAtWF ? wF : Math.Max(wF, 0.5f * ln), 0f, out kk, out beta);
                        tauN = FieldLight.NearTau(c, kk, ln, beta);
                    }
                    float qx = x + v.LightX * ln, qy = y + v.LightY * ln, qz = z + v.LightZ * ln;
                    level = v.Level(qx, qy, wF);
                    float up, down;
                    v.Read(qx, qy, qz, level, stored, out up, out down, out fetches);
                    tauS = tauN + up;
                    tauC = up + down;
                }
                else tauS = FieldLight.SunTau(v, stored, cover, x, y, z, wF, FieldLight.CoverScaleM(f), out tauC, out taps, out fetches, out level);
                if (first != null && first[0] < 0f)
                {
                    first[0] = level;
                    first[1] = tauS;
                    first[2] = z;
                }
                float sun, sky;
                FieldLight.Sources(vx * sx + vy * sy + vz * sz, tauS, tauC, v.LightZ, sz, -vz, out sun, out sky);
                return SunE * sun + SkyA * sky;
            };
        }

        // Renders the crop (x0, y0) .. (x0 + w, y0 + h) of the scene's PNG (row 0 at the top) of the view over `frames` frames (frame s: STBN
        // slice s, jitter Halton(s + 1, 2 / 3) - 1/2, FieldScene.SetSlice) and writes the means. Returns the samples per marched ray.
        internal static double Render(string tag, DensityFieldSlice f, string view, int x0, int y0, int w, int h, int frames, bool light, bool tapOff = false)
        {
            var first = new float[3];
            var lvl = new float[w * h];
            var tauFirst = new float[w * h];
            var zFirst = new float[w * h];
            var watch = Stopwatch.StartNew();
            OccupiedRegion region = Region(f);
            MarchCamera cam = Camera(view, region.TopM);
            PlaceFrame place = S0MarchPoses.Place;
            MarchConstants k = MarchConstants.Build(cam, DisplayH, place, region, Settings(), f.OverlapLengthM, 0);
            float slope0 = f.ClearFootSlope;
            f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
            var rule = new FieldRayMarch.Rule();
            var counts = new FieldRayMarch.Counts();
            var a = new float[w * h];
            var l = new float[w * h];
            var dsp = new float[w * h];
            var capPx = new float[w * h];
            var sppPx = new float[w * h];
            try
            {
                for (int s = 0; s < frames; s++)
                {
                    float jx = Halton(s + 1, 2) - 0.5f, jy = Halton(s + 1, 3) - 0.5f;
                    if (light)
                    {
                        double cxd, cyd, czd;
                        place.Chart(cam.Position, out cxd, out cyd, out czd);
                        rule.LightJ = Light(f, (float)cxd, (float)cyd, tapOff, first);
                    }
                    for (int r = 0; r < h; r++)
                    {
                        int py = H - 1 - (y0 + r);
                        for (int c = 0; c < w; c++)
                        {
                            int px = x0 + c;
                            float xi = Stbn.At(px, py, s);
                            float lum;
                            long cap0 = counts.CapHits, n0 = counts.Samples;
                            first[0] = -1f;
                            first[1] = first[2] = 0f;
                            float al = FieldRayMarch.Pixel(f, cam, place, k, px + jx, py + jy, xi, rule, counts, out lum);
                            int i = r * w + c;
                            lvl[i] += first[0] / frames;
                            tauFirst[i] += first[1] / frames;
                            zFirst[i] += first[2] / frames;
                            capPx[i] += (counts.CapHits - cap0) / (float)frames;
                            sppPx[i] += (counts.Samples - n0) / (float)frames;
                            a[i] += al / frames;
                            l[i] += lum / frames;
                            dsp[i] += (al > 1e-6f ? al * (float)Math.Pow(Math.Max(lum / al, 0f), 1.0 / 2.2) : 0f) / frames;
                        }
                    }
                }
            }
            finally
            {
                f.ClearFootSlope = slope0;
            }
            string o = Out;
            Write(Path.Combine(o, tag + ".alpha.f32"), a);
            Write(Path.Combine(o, tag + ".lum.f32"), l);
            Write(Path.Combine(o, tag + ".disp.f32"), dsp);
            Write(Path.Combine(o, tag + ".cap.f32"), capPx);
            Write(Path.Combine(o, tag + ".spp.f32"), sppPx);
            Write(Path.Combine(o, tag + ".lvl.f32"), lvl);
            Write(Path.Combine(o, tag + ".tau1.f32"), tauFirst);
            Write(Path.Combine(o, tag + ".z1.f32"), zFirst);
            double spr = counts.Samples / (double)Math.Max(counts.MarchedRays, 1);
            File.WriteAllText(Path.Combine(o, tag + ".txt"), string.Format(CultureInfo.InvariantCulture,
                "{0} {1} frames {2} view {3} crop {4} {5} samples_per_ray {6:0.00} requeries_per_ray {7:0.000} skips_per_step {8:0.000} s {9:0.0}\n",
                w, h, frames, view, x0, y0, spr, counts.Requeries / (double)Math.Max(counts.MarchedRays, 1),
                counts.SkipSteps / (double)Math.Max(counts.Steps, 1), watch.Elapsed.TotalSeconds));
            Console.WriteLine(tag + ": " + w + " x " + h + " x " + frames + " frames, samples / ray " + spr.ToString("0.00", CultureInfo.InvariantCulture) + ", " +
                              watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            return spr;
        }

        internal static void Write(string path, float[] v)
        {
            var b = new byte[v.Length * 4];
            Buffer.BlockCopy(v, 0, b, 0, b.Length);
            File.WriteAllBytes(path, b);
        }

        // FarTerms: per pixel of the orbit_nadir crop the chart point of the ray at the Cu genus's mid-layer height (the pixel centre, no
        // jitter), the warped q (SampleDome's), the footprint read at the scene's footprint w = MarchFootprint(t): g_w = g sqrt(V), the far
        // share at that height for a slab of the march's vertical cell (FarShare with stepV = h_cell) and the lod; and the same with the read
        // lod + extraLod (a candidate's term picture). Written as <tag>.gw.f32, <tag>.far.f32 (and .gw1 / .far1 for the extra lod).
        internal static void FarTerms(string tag, DensityFieldSlice f, int x0, int y0, int w, int h, float extraLod)
        {
            OccupiedRegion region = Region(f);
            MarchCamera cam = Camera("orbit_nadir", region.TopM);
            PlaceFrame place = S0MarchPoses.Place;
            MarchConstants k = MarchConstants.Build(cam, DisplayH, place, region, Settings(), f.OverlapLengthM, 0);
            FieldType t = f.Types[0];
            float zMid = 0.5f * (t.BaseM + t.TopM);
            var gw0 = new float[w * h];
            var far0 = new float[w * h];
            var gw1 = new float[w * h];
            var far1 = new float[w * h];
            var fp = new float[4];
            var m4 = new float[4];
            double rz = place.RadiusM + zMid;
            for (int r = 0; r < h; r++)
            {
                int py = H - 1 - (y0 + r);
                for (int c = 0; c < w; c++)
                {
                    int px = x0 + c;
                    Double3 o = cam.Position, d = cam.Ray(px + 0.5, py + 0.5);
                    double b = Double3.Dot(o, d), cc = Double3.Dot(o, o) - rz * rz, disc = b * b - cc;
                    if (disc < 0) continue;
                    double tt = -b - Math.Sqrt(disc);
                    double x, y, z;
                    place.Chart(o + d * tt, out x, out y, out z);
                    f.Map.Sample((float)x, (float)y, m4);
                    float cover = m4[0];
                    if (!(cover > 0f)) continue;
                    var warp = new float[4];
                    f.Map.Sample((float)x, (float)y, warp);
                    float qx = (float)x + (2f * warp[2] - 1f) * FieldWeatherMap.WarpAmplitudeM, qy = (float)y + (2f * warp[3] - 1f) * FieldWeatherMap.WarpAmplitudeM;
                    float wF = FieldRayMarch.Footprint(k, (float)tt);
                    for (int pass = 0; pass < 2; pass++)
                    {
                        float lod = f.FootLod(t, wF) + (pass == 0 ? 0f : extraLod);
                        float fx, fy;
                        RotateF(qx, qy, DensityFieldSlice.RotFDeg, out fx, out fy);
                        f.Foot.Read(fx * t.FootScale + t.FootOffsetX, fy * t.FootScale + t.FootOffsetY, lod, fp);
                        float v = Math.Max(f.Foot.VarianceAt(lod), FootprintField.VarianceMin);
                        float baseM, semiH, rimM, excess, qd, nh, nv, rampM, capM, gf;
                        f.Dome(t, cover, fp, (float)z, out baseM, out semiH, out rimM, out excess, out qd, out nh, out nv, out rampM, out capM, out gf, wF);
                        float disp = f.BillowDisp(t, qx, qy, (float)z, baseM, t.BillowAmp * semiH, wF);
                        float u;
                        float share = f.FarShare(t, gf, fp[0] * (float)Math.Sqrt(v), v, (float)z, baseM, capM, rimM, disp, t.BandM, k.Step[2], out u, f.ModResidual(lod));
                        int i = r * w + c;
                        if (pass == 0)
                        {
                            gw0[i] = fp[0] * (float)Math.Sqrt(v);
                            far0[i] = share;
                        }
                        else
                        {
                            gw1[i] = fp[0] * (float)Math.Sqrt(v);
                            far1[i] = share;
                        }
                    }
                }
            }
            string ot = Out;
            Write(Path.Combine(ot, tag + ".gw.f32"), gw0);
            Write(Path.Combine(ot, tag + ".far.f32"), far0);
            Write(Path.Combine(ot, tag + ".gw1.f32"), gw1);
            Write(Path.Combine(ot, tag + ".far1.f32"), far1);
            File.WriteAllText(Path.Combine(ot, tag + ".txt"), w + " " + h + " terms extraLod " + extraLod.ToString(CultureInfo.InvariantCulture) + "\n");
        }

        private static void RotateF(float x, float y, float deg, out float rx, out float ry)
        {
            double a = deg * Math.PI / 180.0;
            float c = (float)Math.Cos(a), s = (float)Math.Sin(a);
            rx = c * x - s * y;
            ry = s * x + c * y;
        }

        // (a) far dither: orbit_nadir crop (300, 120) 160 x 160 (the GPU crop of the report), single frame (slice 0) and mean over 4 frames;
        // the far terms. BEFORE = the FS10 state (Fs10StateField: the far read at w); the 12-07 phase-A run of this test ran on the code
        // before FS11 (B), the same state.
        [TestMethod, TestCategory("Explore")]
        public void ExploreFarDitherPictures()
        {
            DensityFieldSlice p = Fs10StateField;
            TapAtWF = true;
            try
            {
                FarTerms("a_terms_product", p, 300, 120, 160, 160, 1f);
                Render("a_orbit_product_single", p, "orbit_nadir", 300, 120, 160, 160, 1, true);
                Render("a_orbit_product_mean4", p, "orbit_nadir", 300, 120, 160, 160, 4, true);
            }
            finally
            {
                TapAtWF = false;
            }
        }

        // (b) horizon diagnostics on the FS10 state: ground_up, ground_up_high, ground_up_deck at the GPU crop (600, 860) 480 x 220, single
        // frame, with the per-pixel cap hits and samples.
        [TestMethod, TestCategory("Explore")]
        public void ExploreHorizonDiagnostics()
        {
            DensityFieldSlice p = Fs10StateField;
            TapAtWF = true;
            try
            {
                foreach (string v in new[] { "ground_up", "ground_up_high", "ground_up_deck" })
                    Render("b_" + v + "_before", p, v, 600, 860, 480, 220, 1, true);
                // the term picture: J without the near tap (the cascade at the sample alone)
                Render("b_ground_up_before_tapoff", p, "ground_up", 600, 860, 480, 220, 1, true, true);
                // the candidate term picture: the tap at max(w_F, ln / 2)
                TapAtWF = false;
                TapHalfLength = true;
                Render("b_ground_up_before_taphalf", p, "ground_up", 600, 860, 480, 220, 1, true);
            }
            finally
            {
                TapHalfLength = false;
                TapAtWF = false;
            }
        }

        // (b) the tap candidate at the near views (ground_up overhead, low_above foreground): the FS10 state with the tap at w_F (the CPU
        // light's FieldLight.SunTau before FS11) and at max(w_F, ln / 2) (TapHalfLength).
        [TestMethod, TestCategory("Explore")]
        public void ExploreTapNearLook()
        {
            DensityFieldSlice p = Fs10StateField;
            bool keep = TapHalfLength;
            try
            {
                foreach (bool half in new[] { false, true })
                {
                    TapHalfLength = half;
                    TapAtWF = !half;
                    string s = half ? "taphalf" : "tapwf";
                    Render("b_near_ground_up_" + s, p, "ground_up", 900, 100, 480, 300, 1, true);
                    Render("b_near_low_above_" + s, p, "low_above", 720, 700, 480, 300, 1, true);
                }
            }
            finally
            {
                TapHalfLength = keep;
                TapAtWF = false;
            }
        }

        // FS11 review RISK 1: the worst pair of Fs7FieldTests.TheSameFieldServesNearAndFar (b) (the same random sequence: Random(31), part (a)'s
        // 800 draws first) with its w, beta, read lod, threshold cover, and the pure near / far shares (FarWeightOverride 0 / 1) at w and at the
        // step; then the same with 1.01 w: a worst jump that halves is a slope, one that stays is a step at a fixed footprint.
        [TestMethod, TestCategory("Explore")]
        public void ExploreNearFarContinuityWorstPair()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldType cu = f.Types[0];
            foreach (float k in new[] { 1.02f, 1.01f })
            {
                var r = new Random(31);
                for (int i = 0; i < 800; i++) r.NextDouble();
                double worst = 0;
                float wx = 0, wy = 0, wz = 0, wc = 0, ww = 0;
                for (int i = 0; i < 2000; i++)
                {
                    float x = (float)r.NextDouble() * 4f * f.Foot.PeriodM, y = (float)r.NextDouble() * 4f * f.Foot.PeriodM;
                    float zz = cu.BaseM + (float)r.NextDouble() * (cu.TopM - cu.BaseM), cover = 0.1f + 0.8f * (float)r.NextDouble();
                    float w = (float)Math.Pow(2.0, 13.0 * r.NextDouble());
                    double d = Math.Abs(f.DomeShare(cu, cover, x, y, zz, w, 0f, 0f, false) - f.DomeShare(cu, cover, x, y, zz, k * w, 0f, 0f, false));
                    if (d > worst)
                    {
                        worst = d;
                        wx = x;
                        wy = y;
                        wz = zz;
                        wc = cover;
                        ww = w;
                    }
                }
                float scale = f.Foot.TexelM / cu.FootScale;
                foreach (float w in new[] { ww, k * ww })
                {
                    float c = f.DomeShare(cu, wc, wx, wy, wz, w, 0f, 0f, false);
                    f.FarWeightOverride = 0f;
                    float cn = f.DomeShare(cu, wc, wx, wy, wz, w, 0f, 0f, false);
                    f.FarWeightOverride = 1f;
                    float cf = f.DomeShare(cu, wc, wx, wy, wz, w, 0f, 0f, false);
                    f.FarWeightOverride = float.NaN;
                    Console.WriteLine("step x" + k.ToString(CultureInfo.InvariantCulture) + ": worst " + worst.ToString("0.0000", CultureInfo.InvariantCulture) +
                                      "; at w " + w.ToString("0.000", CultureInfo.InvariantCulture) + " (cover " + wc.ToString("0.000", CultureInfo.InvariantCulture) +
                                      ", z " + wz.ToString("0.0", CultureInfo.InvariantCulture) + "): beta " + DensityFieldSlice.FarWeight(w, scale).ToString("0.000", CultureInfo.InvariantCulture) +
                                      ", read lod " + f.FootReadLod(cu, w).ToString("0.000", CultureInfo.InvariantCulture) + ", f_T " +
                                      cu.ThresholdCoverOf(wc, w).ToString("0.0000", CultureInfo.InvariantCulture) + ", c " + c.ToString("0.0000", CultureInfo.InvariantCulture) +
                                      ", c_near " + cn.ToString("0.0000", CultureInfo.InvariantCulture) + ", c_far " + cf.ToString("0.0000", CultureInfo.InvariantCulture));
                }
            }
        }

        // FS11 review fix: the horizon and low_above crops with the fixed tap law (beta_tap), the product as built.
        [TestMethod, TestCategory("Explore")]
        public void ExploreFixedPictures()
        {
            DensityFieldSlice p = DensityFieldSliceTests.Field;
            foreach (string v in new[] { "ground_up", "ground_up_high", "ground_up_deck" })
                Render("b_" + v + "_fixed", p, v, 600, 860, 480, 220, 1, true);
            Render("c_low_above_fixed_single", p, "low_above", 720, 150, 480, 300, 1, true);
            Render("b_near_ground_up_fixed", p, "ground_up", 900, 100, 480, 300, 1, true);
        }

        // FS11 review RISK 5: near_side's foreground: every 8th pixel of the whole frame, the first cloudy sample's distance (the CPU march);
        // reported: the share of rays with cloud within 50 / 100 / 200 m and the nearest distance per image quarter.
        [TestMethod, TestCategory("Explore")]
        public void ExploreNearSideForeground()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            OccupiedRegion region = Region(f);
            MarchCamera cam = Camera("near_side", region.TopM);
            PlaceFrame place = S0MarchPoses.Place;
            int n = 0, n50 = 0, n100 = 0, n200 = 0;
            var nearest = new[] { 1e9, 1e9, 1e9, 1e9 };
            for (int py = 4; py < H; py += 8)
                for (int px = 4; px < W; px += 8)
                {
                    Double3 o = cam.Position, d = cam.Ray(px + 0.5, py + 0.5);
                    double vx = Double3.Dot(d, place.East), vy = Double3.Dot(d, place.North), vz = Double3.Dot(d, place.Up);
                    n++;
                    for (double s = 1.0; s <= 200.0; s += 1.0)
                    {
                        double x, y, z;
                        place.Chart(o + d * s, out x, out y, out z);
                        float clr;
                        if (f.Sample((float)x, (float)y, (float)z, (float)(s * cam.FovYRad / H), 1f, (float)vx, (float)vy, (float)vz, 0f, out clr).CVol > 0f)
                        {
                            if (s <= 50) n50++;
                            if (s <= 100) n100++;
                            n200++;
                            // py counts from the bottom row: 2, 3 = the top half
                            int q = (px < W / 2 ? 0 : 1) + (py >= H / 2 ? 2 : 0);
                            nearest[q] = Math.Min(nearest[q], s);
                            break;
                        }
                    }
                }
            Console.WriteLine("near_side " + n + " rays: cloud within 50 m " + n50 + ", 100 m " + n100 + ", 200 m " + n200 + "; nearest per quarter (top-left, top-right, bottom-left, bottom-right) " +
                              nearest[2] + ", " + nearest[3] + ", " + nearest[0] + ", " + nearest[1] + " m");
        }

        // FS11 (B): the after pictures of the product (DensityFieldSliceTests.Field, the FS11 code) at the same crops.
        [TestMethod, TestCategory("Explore")]
        public void ExploreAfterPictures()
        {
            DensityFieldSlice p = DensityFieldSliceTests.Field;
            Render("a_orbit_product_after_single", p, "orbit_nadir", 300, 120, 160, 160, 1, true);
            Render("a_orbit_product_after_mean4", p, "orbit_nadir", 300, 120, 160, 160, 4, true);
            foreach (string v in new[] { "ground_up", "ground_up_high", "ground_up_deck" })
                Render("b_" + v + "_after", p, v, 600, 860, 480, 220, 1, true);
            Render("c_low_above_after_single", p, "low_above", 720, 150, 480, 300, 1, true);
            Render("c_flight_3km_after_single", p, "flight_3km", 720, 400, 480, 270, 1, true);
            Render("c_near_side_after_single", p, "near_side", 720, 300, 480, 300, 1, true);
        }

        // (a) the knob fs5form at the same crop (its own build: about as long as the player's 517 s).
        [TestMethod, TestCategory("Explore")]
        public void ExploreFarDitherPicturesFs5Form()
        {
            DensityFieldSlice k5 = Fs5FormField;
            Render("a_orbit_fs5form_single", k5, "orbit_nadir", 300, 120, 160, 160, 1, true);
            Render("a_orbit_fs5form_mean4", k5, "orbit_nadir", 300, 120, 160, 160, 4, true);
        }

        // (c) low_above mid rows and flight_3km: CPU crops (single frame) and the near share's sections: x-z at y = 6 km (x 3.6 .. 4.8 km,
        // z 100 .. 400 m, 1 m texels) and x-y at z = 200 m and 300 m (x 3.9 .. 4.3 km, y 5.8 .. 6.2 km), footprint 1.5 m, vertical ray, step 0
        // (the dome's share as the march's sample sees it at the mid rows' footprint).
        [TestMethod, TestCategory("Explore")]
        public void ExploreLowAboveAndFlightPictures()
        {
            DensityFieldSlice p = Fs10StateField;
            TapAtWF = true;
            try
            {
                Section("c_section_xz", p, 3600f, 6000f, 1f, 0f, 1200, 100f, 300, true);
                Section("c_section_xy200", p, 3900f, 5800f, 1f, 1f, 400, 200f, 400, false);
                Section("c_section_xy300", p, 3900f, 5800f, 1f, 1f, 400, 300f, 400, false);
                Render("c_low_above_product_single", p, "low_above", 720, 150, 480, 300, 1, true);
                Render("c_flight_3km_product_single", p, "flight_3km", 720, 400, 480, 270, 1, true);
            }
            finally
            {
                TapAtWF = false;
            }
        }

        // A section of the share c (vertical ray, footprint 1.5 m, step 0): vertical (x-z: n columns along x from x0, nz rows of 1 m from z0,
        // top row = highest z) or horizontal (x-y at height z0: n x nz texels of `step` m from (x0, y0), top row = largest y).
        private static void Section(string tag, DensityFieldSlice f, float x0, float y0, float step, float unused, int n, float z0, int nz, bool vertical)
        {
            var c = new float[n * nz];
            for (int r = 0; r < nz; r++)
                for (int i = 0; i < n; i++)
                {
                    float x = x0 + (i + 0.5f) * step, y = vertical ? y0 : y0 + (nz - 1 - r + 0.5f) * step, z = vertical ? z0 + (nz - 1 - r + 0.5f) : z0;
                    float clear;
                    c[r * n + i] = f.Sample(x, y, z, 1.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol;
                }
            string o = Out;
            Write(Path.Combine(o, tag + ".far.f32"), c);
            File.WriteAllText(Path.Combine(o, tag + ".txt"), n + " " + nz + " section\n");
        }

        // (C) a near_side position outside the cloud bodies: at 250 m (the pose's height in the Cu layer), heading 90, pitch 0, the first
        // candidate (x from 2 km west in 100 m steps, y 6 km then +-200 / 400 m) where the camera point, six points 40 m about it and the
        // view ray's first 150 m (2 m spacing) hold no cloud (c = 0 at the footprint 0.5 m).
        [TestMethod, TestCategory("Explore")]
        public void ExploreNearSideClearPosition()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            const float z = 250f, r = 40f;
            foreach (float y in new[] { 6000f, 5800f, 6200f, 5600f, 6400f })
                for (float x = 2000f; x >= -2000f; x -= 100f)
                {
                    bool clear = true;
                    float clr;
                    float[][] offs = { new[] { 0f, 0f, 0f }, new[] { r, 0f, 0f }, new[] { -r, 0f, 0f }, new[] { 0f, r, 0f }, new[] { 0f, -r, 0f }, new[] { 0f, 0f, r }, new[] { 0f, 0f, -r } };
                    foreach (float[] o in offs)
                        if (f.Sample(x + o[0], y + o[1], z + o[2], 0.5f, 0f, 0f, 0f, 1f, 0f, out clr).CVol > 0f) clear = false;
                    for (float s = 2f; clear && s <= 150f; s += 2f)
                        if (f.Sample(x + s, y, z, 0.5f, 2f, 1f, 0f, 0f, 0f, out clr).CVol > 0f) clear = false;
                    if (clear)
                    {
                        Console.WriteLine("near_side clear position: x " + x + " m, y " + y + " m, z " + z + " m");
                        return;
                    }
                }
            Assert.Fail("no clear near_side position found");
        }

        // (d) THE EMPTY CELL'S EXIT (DensityFieldSlice.EmptyCellExitOn; bars written before the first run, 2026-12-07): every skip that starts in
        // an empty map cell stays in that cell along the true chart path (FieldRayMarch.Rule.CheckEmptySkips, 2 m spacing): 0 violations, at
        // every 24th pixel of the scene's views, with the empty-field measurement (MeasureEmpty, the GPU's _FsMeasure.y = 1) at ground_up,
        // orbit_nadir, limb, flight_20km and with the product map at flight_3km, flight_20km, orbit_slant, deck_nadir. Reported: samples per
        // marched ray with the exit on and off (the FS10 rule).
        [TestMethod]
        public void TheEmptyCellExitStaysInTheCell()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            OccupiedRegion region = Region(f);
            PlaceFrame place = S0MarchPoses.Place;
            float slope0 = f.ClearFootSlope;
            bool on0 = f.EmptyCellExitOn, empty0 = f.MeasureEmpty;
            long violations = 0, skips = 0;
            try
            {
                var cases = new[]
                {
                    new { V = "ground_up", E = true }, new { V = "orbit_nadir", E = true }, new { V = "limb", E = true }, new { V = "flight_20km", E = true },
                    new { V = "flight_3km", E = false }, new { V = "flight_20km", E = false }, new { V = "orbit_slant", E = false }, new { V = "deck_nadir", E = false },
                };
                foreach (var cs in cases)
                {
                    MarchCamera cam = Camera(cs.V, region.TopM);
                    MarchConstants k = MarchConstants.Build(cam, DisplayH, place, region, Settings(), f.OverlapLengthM, 0);
                    f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                    f.MeasureEmpty = cs.E;
                    var cOn = new FieldRayMarch.Counts();
                    var cOff = new FieldRayMarch.Counts();
                    for (int py = 12; py < H; py += 24)
                        for (int px = 12; px < W; px += 24)
                        {
                            float xi = Stbn.At(px, py, 0);
                            f.EmptyCellExitOn = true;
                            FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, new FieldRayMarch.Rule { CheckEmptySkips = true }, cOn);
                            f.EmptyCellExitOn = false;
                            FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, new FieldRayMarch.Rule(), cOff);
                        }
                    violations += cOn.EmptySkipViolations;
                    skips += cOn.EmptySkips;
                    Console.WriteLine(cs.V + (cs.E ? " (empty field)" : " (product map)") + ": samples / marched ray exit on " +
                                      (cOn.Samples / (double)Math.Max(cOn.MarchedRays, 1)).ToString("0.00", CultureInfo.InvariantCulture) + ", off (FS10) " +
                                      (cOff.Samples / (double)Math.Max(cOff.MarchedRays, 1)).ToString("0.00", CultureInfo.InvariantCulture) + "; empty-cell skips " +
                                      cOn.EmptySkips + ", violations " + cOn.EmptySkipViolations + "; alpha sum on " +
                                      cOn.Alpha.ToString("0.000", CultureInfo.InvariantCulture) + ", off " + cOff.Alpha.ToString("0.000", CultureInfo.InvariantCulture));
                }
            }
            finally
            {
                f.ClearFootSlope = slope0;
                f.EmptyCellExitOn = on0;
                f.MeasureEmpty = empty0;
            }
            Assert.IsTrue(skips > 0, "empty-cell skips checked");
            Assert.AreEqual(0L, violations, "skips that left their empty cell");
        }

        // (D) THE UPPER BOUND OF AN IN-LAYER SKIP: samples per marched ray of the product march (FieldRayMarch, the scene's settings) and of
        // the same march with the PERFECT skip (Rule.OracleStepM 1 m: every clear sample skips to 1 m before the next cloud, capped at
        // ClearMaxM), every 32nd pixel of ground_up and near_side. A slope-bound skip can at most reach the perfect skip's saving.
        [TestMethod, TestCategory("Explore")]
        public void ExplorePerfectSkipSaving()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            OccupiedRegion region = Region(f);
            PlaceFrame place = S0MarchPoses.Place;
            float slope0 = f.ClearFootSlope;
            try
            {
                foreach (string view in new[] { "ground_up", "near_side" })
                {
                    MarchCamera cam = Camera(view, region.TopM);
                    MarchConstants k = MarchConstants.Build(cam, DisplayH, place, region, Settings(), f.OverlapLengthM, 0);
                    f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                    var cP = new FieldRayMarch.Counts();
                    var cO = new FieldRayMarch.Counts();
                    double da = 0;
                    int n = 0;
                    for (int py = 16; py < H; py += 32)
                        for (int px = 16; px < W; px += 32)
                        {
                            float xi = Stbn.At(px, py, 0);
                            float a0 = FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, new FieldRayMarch.Rule(), cP);
                            float a1 = FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, new FieldRayMarch.Rule { OracleStepM = 1f }, cO);
                            da += Math.Abs(a1 - a0);
                            n++;
                        }
                    double sp = cP.Samples / (double)Math.Max(cP.MarchedRays, 1), so = cO.Samples / (double)Math.Max(cO.MarchedRays, 1);
                    double clearP = cP.StepsAfterClear / (double)Math.Max(cP.Steps, 1);
                    Console.WriteLine(view + ": " + n + " rays; samples / marched ray product " + sp.ToString("0.00", CultureInfo.InvariantCulture) + ", perfect skip " +
                                      so.ToString("0.00", CultureInfo.InvariantCulture) + " (" + (100.0 * (1 - so / sp)).ToString("0.0", CultureInfo.InvariantCulture) +
                                      " % fewer); steps after a clear sample " + clearP.ToString("0.000", CultureInfo.InvariantCulture) + "; mean |d alpha| " +
                                      (da / Math.Max(n, 1)).ToString("0.0000", CultureInfo.InvariantCulture));
                }
            }
            finally
            {
                f.ClearFootSlope = slope0;
            }
        }

    }
}
