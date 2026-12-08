using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // FS14 CPU-TWIN PICTURES AND MAPS (S0-PLAN FS14; no GPU run). One process per law (DensityFieldSlice.SizeLaw is static):
    //   prod  the FS14 product (the wide band + the size dome, g 0.85, 2 taps beyond c1, the 5.6 m billow octave plain);
    //   fs13  the FS13 state for the before column (SizeLaw Fs13Band, 3 taps beyond c1, 4 tiled billow octaves; the phase stays 0.85, named);
    // on the product sheet (W-v 3.5), the same seeds. Per process:
    //   size maps (Fs13Explore.ColumnMap: the Cu column optical depth at a 1 m footprint, billows included) over 16.4 km at 16 m and 4.1 km at
    //   4 m inside the Cu patch (<tag>_big / _fine .map.f32), a footprint map (the blended g, 61 km at 60 m: the tile's repetition) and the
    //   colmap (2 km at 4 m: the billow lattice) as Fs13Explore.ExploreRepeat;
    //   the near bodies' H / W (Fs12Explore.StudyLine) into <tag>_study.txt;
    //   crops of FS14_VIEWS (view:x0:y0:w:h) and FS14_CAMS (name:x:y:alt:heading:pitch) through Fs12Explore.Render with the counters (dome
    //   evaluations, size fetches, turret reads, billow reads) in <tag>.txt.
    // Environment: FS12_OUT, FS14_LAW, FS14_TAG, FS14_VIEWS, FS14_CAMS, FS14_MAPS (1/0), FS14_STUDY (1/0), FS14_FRAMES.
    [TestClass]
    public class Fs14Explore
    {
        private static string Env(string name, string fallback)
        {
            string v = Environment.GetEnvironmentVariable(name);
            return string.IsNullOrEmpty(v) ? fallback : v;
        }

        // The law's switches (returns the restore action).
        internal static Action Apply(string law)
        {
            DensityFieldSlice.SizeLawKind keepLaw = DensityFieldSlice.SizeLaw;
            int keepFar = FieldLight.TapPointsFar;
            bool fs13 = law == "fs13";
            DensityFieldSlice.SizeLaw = fs13 ? DensityFieldSlice.SizeLawKind.Fs13Band : DensityFieldSlice.SizeLawKind.SizeDome;
            FieldLight.TapPointsFar = fs13 ? FieldLight.TapPoints : FieldLight.TapPointsFar;
            DensityFieldSlice.SmallGateScale = float.Parse(Env("FS14_GATE", "1"), CultureInfo.InvariantCulture);
            FootprintField.SharpOn = Env("FS14_SHARP", "1") == "1";
            FootprintField.SizeRenormOn = Env("FS14_RENORM", "1") == "1";
            DensityFieldSlice.TopMidOverride = float.Parse(Env("FS14_TOPMID", "NaN"), CultureInfo.InvariantCulture);
            DensityFieldSlice.FootSeedOverride = uint.Parse(Env("FS14_SEED", "0"), CultureInfo.InvariantCulture);
            DensityFieldSlice.ModZero = Env("FS14_MODZERO", "0") == "1";
            FootprintField.ModTwoOctaves = Env("FS14_MOD2", "0") == "1";
            FieldLightVolume.FadeOverride = float.Parse(Env("FS14_FADE", "NaN"), CultureInfo.InvariantCulture);
            // phase F: the smooth modulation texture (3), the size channel's smallest box (R2) and its upsampling (R9)
            // FS15 (3) diagnosis: the sun / sky terms and the near tap's jitter
            float keepSun = Fs12Explore.SunGain, keepSky = Fs12Explore.SkyGain;
            bool keepJit = FieldLight.TapJitterOn;
            Fs12Explore.SunGain = float.Parse(Env("FS15_SUN", keepSun.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
            Fs12Explore.SkyGain = float.Parse(Env("FS15_SKY", keepSky.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
            FieldLight.TapJitterOn = Env("FS15_JITTER", keepJit ? "1" : "0") == "1";
            bool keepFarSoft = DensityFieldSlice.FarSoftOn;
            DensityFieldSlice.FarSoftOn = Env("FS15_FARSOFT", DensityFieldSlice.FarSoftOn ? "1" : "0") == "1";
            bool keepModTex = FootprintField.ModTextureOn, keepSpline = FootprintField.SizeUpsampleBSpline;
            int keepBoxJ = FootprintField.SizeBoxJMin;
            FootprintField.ModTextureOn = Env("FS14_MODTEX", FootprintField.ModTextureOn ? "1" : "0") == "1";
            FootprintField.SizeBoxJMin = int.Parse(Env("FS14_BOXJ", FootprintField.SizeBoxJMin.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
            FootprintField.SizeUpsampleBSpline = Env("FS14_BSPLINE", FootprintField.SizeUpsampleBSpline ? "1" : "0") == "1";
            // FS16 / FS16b measurement: optional float statics of DensityFieldSlice set by name from the environment (FS16_STATICS =
            // "Name=value;Name=value"). FS16's statics are withdrawn; since FS19 the source holds the MEASUREMENT-ONLY evolution switch
            // EvolveW (0 = off, the product; kept for the evolution package, DensityFieldSlice "FS19 (2) MEASUREMENT"). A name that is
            // missing, const or readonly throws, so a variant never runs silently as the product.
            Action keepStatics = SetStatics(Env("FS16_STATICS", ""));
            // FS17 (1) measurement: FS17_COMP=0 bakes the FS14 box channel (the convex blend and the centred renormalisation stay)
            bool keepComp = FootprintField.SizeComponentsOn;
            FootprintField.SizeComponentsOn = Env("FS17_COMP", keepComp ? "1" : "0") == "1";
            // FS17 (3) measurement: FS17_EARLY=0 the billow sum's early out off (the direct march); FS17_CHECKSKIP=<m> every clear skip
            // checked at that spacing
            bool keepEarly = DensityFieldSlice.EarlyOutOn;
            DensityFieldSlice.EarlyOutOn = Env("FS17_EARLY", keepEarly ? "1" : "0") == "1";
            Fs12Explore.CheckSkipStepM = float.Parse(Env("FS17_CHECKSKIP", "0"), CultureInfo.InvariantCulture);
            // FS18 cost levers (FieldCost): FS18_BASE = fs17 (every lever off) or prod (the product values), then single overrides
            if (Env("FS18_BASE", "prod") == "fs17") FieldCost.Fs17();
            else FieldCost.Reset();
            FieldCost.LightCutW = float.Parse(Env("FS18_LIGHTW", FieldCost.LightCutW.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
            FieldCost.LightCutAccum = Env("FS18_LIGHTACC", FieldCost.LightCutAccum ? "1" : "0") == "1";
            FieldCost.TMin = float.Parse(Env("FS18_TMIN", FieldCost.TMin.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
            FieldCost.BillowLodCut = float.Parse(Env("FS18_LODCUT", FieldCost.BillowLodCut.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
            FieldCost.BillowTCut = float.Parse(Env("FS18_TCUT", FieldCost.BillowTCut.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
            FieldCost.BillowTCutFirst = int.Parse(Env("FS18_TCUTFIRST", FieldCost.BillowTCutFirst.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
            FieldCost.ClearFloorM = float.Parse(Env("FS18_FLOOR", FieldCost.ClearFloorM.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
            Fs11Explore.NMax = float.Parse(Env("FS18_NMAX", "256"), CultureInfo.InvariantCulture);
            // FS19 (2) the evolution blend measurement (DensityFieldSlice.EvolveW by FS16_STATICS "EvolveW=0.5"; FS19_SIZE 0 convex A / 1
            // S blend; FS19_BILLOWS 1 the erosion of both phases); FS19_UT the band displacement's time (Build)
            DensityFieldSlice.EvolveSize = (DensityFieldSlice.EvolveSizeKind)int.Parse(Env("FS19_SIZE", "0"), CultureInfo.InvariantCulture);
            DensityFieldSlice.EvolveBillows = Env("FS19_BILLOWS", "0") == "1";
            return () =>
            {
                DensityFieldSlice.EvolveSize = DensityFieldSlice.EvolveSizeKind.ConvexA;
                DensityFieldSlice.EvolveBillows = false;
                Fs11Explore.NMax = 256f;
                FieldCost.Reset();
                FootprintField.SizeComponentsOn = keepComp;
                DensityFieldSlice.EarlyOutOn = keepEarly;
                Fs12Explore.CheckSkipStepM = 0f;
                keepStatics();
                DensityFieldSlice.FarSoftOn = keepFarSoft;
                Fs12Explore.SunGain = keepSun;
                Fs12Explore.SkyGain = keepSky;
                FieldLight.TapJitterOn = keepJit;
                FootprintField.ModTextureOn = keepModTex;
                FootprintField.SizeBoxJMin = keepBoxJ;
                FootprintField.SizeUpsampleBSpline = keepSpline;
                DensityFieldSlice.ModZero = false;
                FootprintField.ModTwoOctaves = false;
                FieldLightVolume.FadeOverride = float.NaN;
                DensityFieldSlice.SmallGateScale = 1f;
                FootprintField.SharpOn = true;
                FootprintField.SizeRenormOn = true;
                DensityFieldSlice.TopMidOverride = float.NaN;
                DensityFieldSlice.FootSeedOverride = 0;
                DensityFieldSlice.SizeLaw = keepLaw;
                FieldLight.TapPointsFar = keepFar;
            };
        }

        private static Action SetStatics(string spec)
        {
            var undo = new List<Action>();
            foreach (string item in spec.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] kv = item.Split('=');
                System.Reflection.FieldInfo fi = typeof(DensityFieldSlice).GetField(kv[0].Trim(),
                    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (fi == null || fi.IsLiteral || fi.IsInitOnly || fi.FieldType != typeof(float))
                    throw new InvalidOperationException("FS16_STATICS: no settable float static DensityFieldSlice." + kv[0]);
                object keep = fi.GetValue(null);
                fi.SetValue(null, float.Parse(kv[1], CultureInfo.InvariantCulture));
                undo.Add(() => fi.SetValue(null, keep));
            }
            return () => undo.ForEach(a => a());
        }

        internal static DensityFieldSlice Build(string law)
        {
            DensityFieldSlice f = DensityFieldSlice.Build(Fs13Explore.Stub(Fs13Explore.Sheet("prod")));
            if (law == "fs13") f.BillowTiledOctaves = 4;
            // FS19: the reduced advection phases (and the measurement's phase B) at FS19_UT (0: the static field)
            f.SetAdvectionUt(double.Parse(Env("FS19_UT", "0"), CultureInfo.InvariantCulture));
            return f;
        }

        [TestMethod, TestCategory("Explore")]
        public void ExploreSizeLaw()
        {
            string law = Env("FS14_LAW", "prod"), tag = Env("FS14_TAG", "s0") + "_" + law;
            Action restore = Apply(law);
            try
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                DensityFieldSlice f = Build(law);
                string info = string.Format(CultureInfo.InvariantCulture,
                    "law {0} build_s {1:0.0} cu_base {2:0.0} cu_top {3:0.0} rim_max {4:0.0} billow_period {5:0.0} foot_lambda {6:0.0}-{7:0.0} foot_texel {8:0.00} "
                    + "foot_period {9:0} size_on {10} aspect_k {11:0.00} size_levels {12} foot_mb {13:0.0} size_mb {14:0.00}",
                    law, watch.Elapsed.TotalSeconds, f.Types[0].BaseM, f.Types[0].TopM, f.Types[0].RimMaxM, f.Types[0].BillowPeriodM,
                    f.Foot.LambdaMinM, f.Foot.LambdaMaxM, f.Foot.TexelM, f.Foot.PeriodM, f.SizeDomeOn ? 1 : 0, DensityFieldSlice.SizeAspectK,
                    f.Foot.SizeInA ? 1 : 0, MipBytes(f.Foot.Mips) / 1e6, 0.0);
                info += string.Format(CultureInfo.InvariantCulture, " size_fit_a {0:0.0000} size_fit_b {1:0.0000} size_sets {2} size_mean {3:0.0000} components {4}",
                    f.Foot.SizeFitA, f.Foot.SizeFitB, f.Foot.SizeSets, f.Foot.AMean, FootprintField.SizeComponentsOn ? 1 : 0);
                info += "\n" + string.Join("\n", f.UnionLog);
                File.WriteAllText(Path.Combine(Fs12Explore.Out, tag + "_info.txt"), info + "\n");
                Console.WriteLine(info);
                Fs12Explore.PoseSv = Fs13Explore.Sheet("prod").Sv;
                if (Env("FS14_STUDY", "1") == "1")
                    File.WriteAllText(Path.Combine(Fs12Explore.Out, tag + "_study.txt"), Fs12Explore.StudyLine(law, f) + "\n");
                if (Env("FS14_MAPS", "1") == "1")
                {
                    // inside the Cu patch (x in [-20, 0) km, y in [-10, 10) km)
                    Fs13Explore.ColumnMap(tag + "_big", f, -18500f, -8000f, 1024, 16f, 16);
                    Fs13Explore.ColumnMap(tag + "_fine", f, -12000f, -2000f, 1024, 4f, 24);
                    Fs13Explore.ColumnMap(tag + "_colmap", f, 3000f - 20000f, 5000f - 5000f, 512, 4f);
                    Fs13Explore.FootMap(tag + "_footmap", f, -30000f, -30000f, 1024, 60f);
                }
                foreach (string cs in Env("FS14_CAMS", "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] p = cs.Split(':');
                    var cam = Fs12Explore.LocalCamera(double.Parse(p[1], CultureInfo.InvariantCulture), double.Parse(p[2], CultureInfo.InvariantCulture),
                        double.Parse(p[3], CultureInfo.InvariantCulture), double.Parse(p[4], CultureInfo.InvariantCulture), double.Parse(p[5], CultureInfo.InvariantCulture));
                    string t = tag + "_" + p[0];
                    Counters c0 = Counters.Of(f);
                    Fs12Explore.RenderCamera(t, f, cam, 480, 270, 960, 540);
                    Counters.Of(f).AppendDiff(c0, Path.Combine(Fs12Explore.Out, t + ".txt"));
                }
                foreach (string vs in Env("FS14_VIEWS", "").Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    string[] p = vs.Split(':');
                    int x0 = int.Parse(p[1]), y0 = int.Parse(p[2]), w = int.Parse(p[3]), h = int.Parse(p[4]);
                    string t = tag + "_" + p[0];
                    Counters c0 = Counters.Of(f);
                    if (Env("FS15_WTRACE", "0") == "1") DensityFieldSlice.WTrace = new List<float>();
                    Fs12Explore.Render(t, f, p[0], x0, y0, w, h, int.Parse(Env("FS14_FRAMES", "1")));
                    if (DensityFieldSlice.WTrace != null)
                    {
                        List<float> wt = DensityFieldSlice.WTrace;
                        DensityFieldSlice.WTrace = null;
                        wt.Sort();
                        Func<double, float> q = pp => wt.Count == 0 ? float.NaN : wt[Math.Min(wt.Count - 1, (int)(pp * wt.Count))];
                        File.AppendAllText(Path.Combine(Fs12Explore.Out, t + ".txt"), string.Format(CultureInfo.InvariantCulture,
                            "cloudy-sample footprint w (m): n {0} p1 {1:0.00} p10 {2:0.00} p50 {3:0.00} p90 {4:0.00} p99 {5:0.00} max {6:0.00}\n",
                            wt.Count, q(0.01), q(0.1), q(0.5), q(0.9), q(0.99), wt.Count > 0 ? wt[wt.Count - 1] : float.NaN));
                    }
                    Fs13Explore.WriteDistance(Path.Combine(Fs12Explore.Out, t + ".dist.f32"), f, p[0], x0, y0, w, h);
                    Counters.Of(f).AppendDiff(c0, Path.Combine(Fs12Explore.Out, t + ".txt"));
                }
            }
            finally
            {
                restore();
                Fs12Explore.PoseSv = double.NaN;
            }
        }

        // FS14 phase C (4): FieldLightTests.TheFarBrightnessMeetsTheFineReferenceAtOrbit under FS14_LAW (prod / fs13), its printed ratio and
        // diagnostics (the assertion caught: a measurement, the test itself unchanged).
        [TestMethod, TestCategory("Explore")]
        public void ExploreFarVsFine()
        {
            Action restore = Apply(Env("FS14_LAW", "prod"));
            try
            {
                try
                {
                    new FieldLightTests().TheFarBrightnessMeetsTheFineReferenceAtOrbit();
                    Console.WriteLine("far vs fine: within the bar");
                }
                catch (AssertFailedException e)
                {
                    Console.WriteLine("far vs fine: " + e.Message);
                }
            }
            finally
            {
                restore();
            }
        }

        // FS14 phase D (3): FieldLightTests.TheLevelAndTheReadAreContinuous under the switches of Apply (the assertion caught, printed).
        [TestMethod, TestCategory("Explore")]
        public void ExploreCascadeJump()
        {
            Action restore = Apply(Env("FS14_LAW", "prod"));
            try
            {
                try
                {
                    new FieldLightTests().TheLevelAndTheReadAreContinuous();
                    Console.WriteLine("cascade jump: within the bar");
                }
                catch (AssertFailedException e)
                {
                    Console.WriteLine("cascade jump: " + e.Message);
                }
            }
            finally
            {
                restore();
            }
        }

        // FS14 phase F checks on a field built under Apply's switches (<tag> = FS14_TAG):
        //   (3) <tag>_mod.map.f32: the modulation m at lod 0 on ExploreB3Window's grid (512 at 24 m from (-13000, -13000));
        //   R9 <tag>_S.map.f32: S at the Cu map cover (lod 0) over 4.1 km at 4 m from (-12000, -2000) (ExploreSizeLaw's fine map);
        //   R9 <tag>_g.map.f32 and <tag>_tilew.map.f32: the footprint's g and the largest tiling weight over 16.4 km at 16 m from (-18500, -8000)
        //     (3 x 3 lattice cells of 4.9 km);
        //   R2 <tag>_plateau.txt: per set (excess > 0, 4-connected, 6 m grid over 9.2 km from (-17500, -6000)) of 150-800 m equivalent
        //     diameter: the hull top (zc + hv semiU, hv from (hv - 1) hv semiU = M_U) regressed on the unclamped metric edge distance
        //     e / (G FootScale) over its plateau (>= rC); slope, the fitted rise over the plateau / the set's mean semiH; <tag>_top.map.f32.
        [TestMethod, TestCategory("Explore")]
        public void ExploreFieldChecks()
        {
            string law = Env("FS14_LAW", "prod"), tag = Env("FS14_TAG", "fc");
            Action restore = Apply(law);
            try
            {
                DensityFieldSlice f = Build(law);
                FieldType t = f.Types[0];
                var o4 = new float[4];
                var w4 = new float[4];
                float wa = f.Warp ? FieldWeatherMap.WarpAmplitudeM : 0f;
                float baseM, semiH, rimM, excess, q, nh, nv, rampM, capM, gf;
                // (3) the modulation map
                var mm = new float[512 * 512];
                for (int j = 0; j < 512; j++)
                    for (int i = 0; i < 512; i++)
                    {
                        f.FootAtLod(t, -13000f + i * 24f, -13000f + j * 24f, 0f, o4);
                        mm[(511 - j) * 512 + i] = o4[2];
                    }
                Fs11Explore.Write(Path.Combine(Fs12Explore.Out, tag + "_mod.map.f32"), mm);
                // R9 the S map and the footprint / tiling-weight maps
                var sm = new float[1024 * 1024];
                var stw = new float[1024 * 1024];
                int[] vi = new int[3], vj = new int[3];
                float[] wn = new float[3];
                double ra = DensityFieldSlice.RotFDeg * Math.PI / 180.0;
                float rcs = (float)Math.Cos(ra), rsn = (float)Math.Sin(ra);
                for (int j = 0; j < 1024; j++)
                    for (int i = 0; i < 1024; i++)
                    {
                        float px = -12000f + i * 4f, py = -2000f + j * 4f;
                        f.Map.Sample(px, py, w4);
                        float qx = px + (2f * w4[2] - 1f) * wa, qy = py + (2f * w4[3] - 1f) * wa;
                        f.FootAtLod(t, qx, qy, 0f, o4);
                        f.Dome(t, w4[0], o4, t.BaseM, out baseM, out semiH, out rimM, out excess, out q, out nh, out nv, out rampM, out capM, out gf,
                            FieldType.ThresholdLevelW0);
                        sm[(1023 - j) * 1024 + i] = f.LastSizeS;
                        float sx = (rcs * qx - rsn * qy) * t.FootScale + t.FootOffsetX, sy = (rsn * qx + rcs * qy) * t.FootScale + t.FootOffsetY;
                        FootprintField.VerticesSharp(sx / f.Foot.GridM, sy / f.Foot.GridM, vi, vj, wn);
                        stw[(1023 - j) * 1024 + i] = Math.Max(wn[0], Math.Max(wn[1], wn[2]));
                    }
                Fs11Explore.Write(Path.Combine(Fs12Explore.Out, tag + "_S.map.f32"), sm);
                Fs11Explore.Write(Path.Combine(Fs12Explore.Out, tag + "_Stilew.map.f32"), stw);
                var gm = new float[1024 * 1024];
                var tw = new float[1024 * 1024];
                for (int j = 0; j < 1024; j++)
                    for (int i = 0; i < 1024; i++)
                    {
                        float qx = -18500f + i * 16f, qy = -8000f + j * 16f;
                        f.FootAtLod(t, qx, qy, 0f, o4);
                        gm[(1023 - j) * 1024 + i] = o4[0];
                        // DensityFieldSlice.FootAtLod's frame (Rotate by RotFDeg, FootScale, offset)
                        float fx = (rcs * qx - rsn * qy) * t.FootScale + t.FootOffsetX;
                        float fy = (rsn * qx + rcs * qy) * t.FootScale + t.FootOffsetY;
                        FootprintField.VerticesSharp(fx / f.Foot.GridM, fy / f.Foot.GridM, vi, vj, wn);
                        tw[(1023 - j) * 1024 + i] = Math.Max(wn[0], Math.Max(wn[1], wn[2]));
                    }
                Fs11Explore.Write(Path.Combine(Fs12Explore.Out, tag + "_g.map.f32"), gm);
                Fs11Explore.Write(Path.Combine(Fs12Explore.Out, tag + "_tilew.map.f32"), tw);
                // R2 the plateau slope per set
                const int N = 1536;
                const float X0 = -17500f, Y0 = -6000f, D = 6f;
                var inSet = new bool[N * N];
                var dmU = new float[N * N];
                var rc = new float[N * N];
                var top = new float[N * N];
                var sh = new float[N * N];
                for (int j = 0; j < N; j++)
                    for (int i = 0; i < N; i++)
                    {
                        float px = X0 + i * D, py = Y0 + j * D;
                        f.Map.Sample(px, py, w4);
                        float qx = px + (2f * w4[2] - 1f) * wa, qy = py + (2f * w4[3] - 1f) * wa;
                        f.FootAtLod(t, qx, qy, 0f, o4);
                        f.Dome(t, w4[0], o4, t.BaseM, out baseM, out semiH, out rimM, out excess, out q, out nh, out nv, out rampM, out capM, out gf,
                            FieldType.ThresholdLevelW0);
                        int k = j * N + i;
                        inSet[k] = excess > 0f && w4[0] > 0.01f;
                        dmU[k] = excess / Math.Max(o4[1] * t.FootScale, 1e-9f);
                        rc[k] = rimM;
                        float liftM = t.BillowAmp * f.LastErosionUnit * semiH;
                        float semiL = t.LowerShare * semiH, semiU = semiH - semiL, zc = baseM + liftM + semiL;
                        float hv = 0.5f * (1f + (float)Math.Sqrt(1f + 4f * liftM / Math.Max(semiU, 1e-3f)));
                        top[k] = zc + hv * semiU;
                        sh[k] = semiH;
                    }
                var topMap = new float[N * N];
                for (int j = 0; j < N; j++)
                    for (int i = 0; i < N; i++)
                        topMap[(N - 1 - j) * N + i] = inSet[j * N + i] ? top[j * N + i] : 0f;
                Fs11Explore.Write(Path.Combine(Fs12Explore.Out, tag + "_top.map.f32"), topMap);
                var label = new int[N * N];
                var lines = new List<string>();
                var slopes = new List<double>();
                var rises = new List<double>();
                var stack = new Stack<int>();
                int sets = 0;
                for (int s0 = 0; s0 < N * N; s0++)
                {
                    if (!inSet[s0] || label[s0] != 0) continue;
                    sets++;
                    var pix = new List<int>();
                    bool edge = false;
                    stack.Push(s0);
                    label[s0] = sets;
                    while (stack.Count > 0)
                    {
                        int k = stack.Pop();
                        pix.Add(k);
                        int x = k % N, y = k / N;
                        if (x == 0 || y == 0 || x == N - 1 || y == N - 1) edge = true;
                        foreach (int nb in new[] { x > 0 ? k - 1 : -1, x < N - 1 ? k + 1 : -1, y > 0 ? k - N : -1, y < N - 1 ? k + N : -1 })
                            if (nb >= 0 && inSet[nb] && label[nb] == 0)
                            {
                                label[nb] = sets;
                                stack.Push(nb);
                            }
                    }
                    double dEq = 2.0 * Math.Sqrt(pix.Count * D * D / Math.PI);
                    if (edge || dEq < 150.0 || dEq > 800.0) continue;
                    // the plateau: dm >= rC; regression of the top on dm
                    double n = 0, sx = 0, sy = 0, sxx = 0, sxy = 0, shMean = 0, dMax = double.MinValue, rcMean = 0, cx = 0, cy = 0;
                    foreach (int k in pix)
                    {
                        shMean += sh[k];
                        cx += k % N;
                        cy += k / N;
                        if (dmU[k] < rc[k]) continue;
                        n++;
                        sx += dmU[k];
                        sy += top[k];
                        sxx += dmU[k] * dmU[k];
                        sxy += dmU[k] * top[k];
                        rcMean += rc[k];
                        dMax = Math.Max(dMax, dmU[k]);
                    }
                    shMean /= pix.Count;
                    if (n < 12) continue;
                    double var = sxx / n - (sx / n) * (sx / n);
                    if (!(var > 1e-6)) continue;
                    double slope = (sxy / n - sx / n * sy / n) / var;
                    rcMean /= n;
                    double rise = slope * (dMax - rcMean) / Math.Max(shMean, 1e-3);
                    slopes.Add(slope);
                    rises.Add(rise);
                    lines.Add(string.Format(CultureInfo.InvariantCulture, "set {0} D {1:0} m centre {2:0} {3:0} plateau_px {4} semiH {5:0.0} rC {6:0.0} dm_max {7:0.0} slope {8:0.000} rise/semiH {9:0.000}",
                        sets, dEq, X0 + cx / pix.Count * D, Y0 + cy / pix.Count * D, n, shMean, rcMean, dMax, slope, rise));
                }
                slopes.Sort();
                rises.Sort();
                int over = 0;
                foreach (double r in rises) if (r > 0.15) over++;
                Func<List<double>, double, double> pct = (l, p) => l.Count == 0 ? double.NaN : l[Math.Min(l.Count - 1, (int)(p * l.Count))];
                string head = string.Format(CultureInfo.InvariantCulture,
                    "plateau sets (150-800 m, plateau >= 12 px) {0}: slope (m top per m edge distance) p10 {1:0.000} median {2:0.000} p90 {3:0.000}; rise/semiH p10 {4:0.000} median {5:0.000} p90 {6:0.000}; share > 0.15 {7:0.000}",
                    rises.Count, pct(slopes, 0.1), pct(slopes, 0.5), pct(slopes, 0.9), pct(rises, 0.1), pct(rises, 0.5), pct(rises, 0.9),
                    rises.Count > 0 ? over / (double)rises.Count : double.NaN);
                lines.Insert(0, head);
                // R7: the baked ceiling cells' Rho (DensityFieldSlice.CeilingCellOf, the _FsCeil texel) and whether a ceiling is active
                foreach (FieldType ty in f.Types)
                    foreach (float[] fr in new[] { new[] { 0.3f, 0.3f }, new[] { 0f, 1f }, new[] { 1f, 1f }, new[] { 0.6f, 0.6f } })
                    {
                        DensityFieldSlice.CeilingCell cell = f.CeilingCellOf(ty, fr[0], fr[1]);
                        float zTop = f.CeilingFrom(ty, cell, 1f, 1f, 1f);
                        lines.Add(string.Format(CultureInfo.InvariantCulture,
                            "ceiling {0} f [{1}, {2}]: Rho {3:0.0000} (table rows from 1/16 = 0.0625) BetaC {4:0.000} ULo {5:0.0} UHi {6:0.0} ZBase {7:0.0} -> ceiling {8} (layer top {9:0.0})",
                            ty.Name, fr[0], fr[1], cell.Rho, cell.BetaC, cell.ULo, cell.UHi, cell.ZBase,
                            float.IsInfinity(zTop) ? "none" : zTop.ToString("0.0", CultureInfo.InvariantCulture), ty.TopM));
                    }
                File.WriteAllLines(Path.Combine(Fs12Explore.Out, tag + "_plateau.txt"), lines);
                Console.WriteLine(string.Join("\n", lines.GetRange(lines.Count - 8, 8)));
                Console.WriteLine(head);
            }
            finally
            {
                restore();
            }
        }

        // FS14 phase F5 (a): the light fill's cover taps of one full fill per cascade with the phase E handover (FieldLightVolume.FillFootM)
        // and without it (the cascade's own voxel as footprint): n = min(FillTapsMax, max(1, ceil(path / step))) up and down, geometry only;
        // the volume laid as FieldLightTests' (centre (3000, 6000) m, the S0 sun).
        [TestMethod, TestCategory("Explore")]
        public void ExploreHandoverCost()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float sx, sy, sz, zb, zt;
            FieldSlicePoses.SunLocal(out sx, out sy, out sz);
            FieldLightVolume.ShellRange(f, out zb, out zt);
            var v = new FieldLightVolume(3000f, 6000f, zb, zt, sx, sy, sz);
            long allOff = 0, allOn = 0, fullOff = 0, fullOn = 0;
            for (int c = 0; c < FieldLightVolume.Cascades; c++)
            {
                long off = 0, on = 0, changed = 0;
                for (int k = 0; k < FieldLightVolume.GridNz; k++)
                    for (int j = 0; j < FieldLightVolume.GridN; j++)
                        for (int i = 0; i < FieldLightVolume.GridN; i++)
                        {
                            float x, y, z;
                            v.VoxelCentre(c, i, j, k, out x, out y, out z);
                            float own = FieldLightVolume.VoxelOf(c), hand = v.FillFootM(c, x, y);
                            off += FillTaps(v, z, own);
                            on += FillTaps(v, z, hand);
                            if (hand < own) changed++;
                        }
                allOff += off;
                allOn += on;
                if (c < 3)
                {
                    fullOff += off;
                    fullOn += on;
                }
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "cascade {0}: taps per full fill own footprint {1}, handover {2} (x{3:0.00}); voxels at a finer footprint {4:0.0} %", c, off, on,
                    on / (double)Math.Max(off, 1), 100.0 * changed / ((double)FieldLightVolume.GridN * FieldLightVolume.GridN * FieldLightVolume.GridNz)));
            }
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "all cascades x{0:0.00}; the full-rate cascades c0-c2 x{1:0.00}",
                allOn / (double)Math.Max(allOff, 1), fullOn / (double)Math.Max(fullOff, 1)));
            // the reads per fill (the CPU twin's counters) of the voxels the handover changes, own footprint vs handover, every 3rd column
            FieldLight.Cover cover = FieldLight.FieldCover(f);
            for (int c = 1; c < 3; c++)
            {
                long[] r0 = new long[3], r1 = new long[3];
                int n = 0;
                for (int k = 0; k < FieldLightVolume.GridNz; k += 4)
                    for (int j = 0; j < FieldLightVolume.GridN; j += 3)
                        for (int i = 0; i < FieldLightVolume.GridN; i += 3)
                        {
                            float x, y, z, u, d, un;
                            v.VoxelCentre(c, i, j, k, out x, out y, out z);
                            float own = FieldLightVolume.VoxelOf(c), hand = v.FillFootM(c, x, y);
                            if (!(hand < own)) continue;
                            n++;
                            long d0 = f.DomeCalls, b0 = f.Billow.TiledReads, v0 = f.Foot.VertexFetches;
                            v.DirectTau(cover, x, y, z, own, out u, out d, out un);
                            r0[0] += f.DomeCalls - d0;
                            r0[1] += f.Billow.TiledReads - b0;
                            r0[2] += f.Foot.VertexFetches - v0;
                            d0 = f.DomeCalls;
                            b0 = f.Billow.TiledReads;
                            v0 = f.Foot.VertexFetches;
                            v.DirectTau(cover, x, y, z, hand, out u, out d, out un);
                            r1[0] += f.DomeCalls - d0;
                            r1[1] += f.Billow.TiledReads - b0;
                            r1[2] += f.Foot.VertexFetches - v0;
                        }
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "cascade {0}, {1} changed voxels: per fill own / handover: dome calls {2:0.0} / {3:0.0}, billow reads {4:0.0} / {5:0.0}, footprint vertex fetches {6:0.0} / {7:0.0}",
                    c, n, r0[0] / (double)Math.Max(n, 1), r1[0] / (double)Math.Max(n, 1), r0[1] / (double)Math.Max(n, 1), r1[1] / (double)Math.Max(n, 1),
                    r0[2] / (double)Math.Max(n, 1), r1[2] / (double)Math.Max(n, 1)));
            }
        }

        // FS14 phase F5 (a): the light fill's reads per voxel fill (FillTau(cover) as the LightFill kernel, c0-c2, every 4th column and
        // slice) under FS14_LAW (prod / fs13): dome calls, footprint vertex fetches, billow reads (the CPU twin's counters).
        [TestMethod, TestCategory("Explore")]
        public void ExploreFillReads()
        {
            string law = Env("FS14_LAW", "prod");
            Action restore = Apply(law);
            try
            {
                DensityFieldSlice f = Build(law);
                float sx, sy, sz, zb, zt;
                FieldSlicePoses.SunLocal(out sx, out sy, out sz);
                FieldLightVolume.ShellRange(f, out zb, out zt);
                var v = new FieldLightVolume(3000f, 6000f, zb, zt, sx, sy, sz);
                FieldLight.Cover cover = FieldLight.FieldCover(f);
                for (int c = 0; c < 3; c++)
                {
                    long d0 = f.DomeCalls, b0 = f.Billow.TiledReads, v0 = f.Foot.VertexFetches, t0 = f.TurretCalls;
                    int n = 0;
                    for (int k = 0; k < FieldLightVolume.GridNz; k += 4)
                        for (int j = 0; j < FieldLightVolume.GridN; j += 4)
                            for (int i = 0; i < FieldLightVolume.GridN; i += 4)
                            {
                                float u, d, un;
                                v.FillTau(c, i, j, k, cover, out u, out d, out un);
                                n++;
                            }
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "law {0} cascade {1}: per voxel fill: dome calls {2:0.00}, footprint vertex fetches {3:0.00}, billow reads {4:0.00}, turret calls {5:0.00}",
                        law, c, (f.DomeCalls - d0) / (double)n, (f.Foot.VertexFetches - v0) / (double)n, (f.Billow.TiledReads - b0) / (double)n,
                        (f.TurretCalls - t0) / (double)n));
                }
            }
            finally
            {
                restore();
            }
        }

        private static long FillTaps(FieldLightVolume v, float z, float footM)
        {
            float stepM = Math.Min(footM, FieldLightVolume.FillSlices * v.DzM / FieldLight.Mu0(v.LightZ));
            long n = 0;
            foreach (float path in new[] { FieldLight.PathUpM(v.ZTopM, z, v.LightZ), FieldLight.PathDownM(v.ZBaseM, z, v.LightZ) })
                if (path > 0f)
                    n += Math.Min(FieldLightVolume.FillTapsMax, Math.Max(1, (int)Math.Ceiling(path / (stepM > 0f ? stepM : footM))));
            return n;
        }

        // FS14 phase E (4): the Fs5 gate's B3 window (Fs7FieldTests.TheDomeTopsPassTheCpuGateAgainstFs5Form: 160 x 160 columns at 6 m from
        // (-9000, -9000) m, forced Cu cover 0.3 / 0.6) in its context: the Cu column optical depth over 12.3 km at 24 m from (-13000, -13000)
        // m and the modulation m (the gate's input; since phase F (3) from its own untiled texture) on the same grid; <tag>_b3ctx_<cover>.map.f32,
        // <tag>_b3mod.map.f32;
        // phase F: the windows the test chooses now (Fs7FieldTests.ChooseWindow) in <tag>_b3windows.txt.
        [TestMethod, TestCategory("Explore")]
        public void ExploreB3Window()
        {
            Action restore = Apply(Env("FS14_LAW", "prod"));
            try
            {
                DensityFieldSlice f = DensityFieldSliceTests.Field;
                string tag = Env("FS14_TAG", "b3");
                float[] keep = f.ForcedCover;
                try
                {
                    foreach (float cover in new[] { 0.3f, 0.6f })
                    {
                        f.ForcedCover = new[] { cover, 0f };
                        Fs13Explore.ColumnMap(tag + "_b3ctx_" + (int)(cover * 10), f, -13000f, -13000f, 512, 24f, 16);
                    }
                }
                finally
                {
                    f.ForcedCover = keep;
                }
                // phase F (2): the window the test now chooses (Fs7FieldTests.ChooseWindow) per cover
                var wl = new System.Collections.Generic.List<string>();
                foreach (float cover in new[] { 0.3f, 0.6f })
                {
                    float wx, wy;
                    double wc, mc;
                    Fs7FieldTests.ChooseWindow(f, f.Types[0], cover, 160, 6f, out wx, out wy, out wc, out mc);
                    wl.Add(string.Format(CultureInfo.InvariantCulture, "{0} {1} {2} {3:0.000} {4:0.000}", cover, wx, wy, wc, mc));
                }
                File.WriteAllLines(Path.Combine(Fs12Explore.Out, tag + "_b3windows.txt"), wl);
                var m = new float[512 * 512];
                var o4 = new float[4];
                for (int j = 0; j < 512; j++)
                    for (int i = 0; i < 512; i++)
                    {
                        f.FootAtLod(f.Types[0], -13000f + i * 24f, -13000f + j * 24f, 0f, o4);
                        m[(511 - j) * 512 + i] = o4[2];
                    }
                Fs11Explore.Write(Path.Combine(Fs12Explore.Out, tag + "_b3mod.map.f32"), m);
            }
            finally
            {
                restore();
            }
        }

        // FS14 phase D (3): the cascade-edge crossings of TheLevelAndTheReadAreContinuous one by one (position, levels, the reads of both
        // sides, the stored union), the same line and stepping as the test.
        [TestMethod, TestCategory("Explore")]
        public void ExploreCascadeCrossings()
        {
            Action restore = Apply(Env("FS14_LAW", "prod"));
            try
            {
                DensityFieldSlice f = DensityFieldSliceTests.Field;
                float sx, sy, sz;
                FieldSlicePoses.SunLocal(out sx, out sy, out sz);
                FieldLight.Extinction ext = FieldLight.FieldExtinction(f);
                const float cx = 3000f, cy = 6000f, step = 0.5f, z = 250f;
                float zb, zt;
                FieldLightVolume.ShellRange(f, out zb, out zt);
                var v = new FieldLightVolume(cx, cy, zb, zt, sx, sy, sz);
                FieldLight.Cover cover = FieldLight.FieldCover(f);
                var memo = new System.Collections.Generic.Dictionary<long, float[]>();
                Func<int, int, int, int, float[]> stored = (c, i, j, k) =>
                {
                    long key = (((long)c * FieldLightVolume.GridN + i) * FieldLightVolume.GridN + j) * FieldLightVolume.GridNz + k;
                    float[] val;
                    if (!memo.TryGetValue(key, out val))
                    {
                        val = v.FillStored(c, i, j, k, cover);
                        memo[key] = val;
                    }
                    return val;
                };
                double ang = 0.61;
                float dx = (float)Math.Cos(ang), dy = (float)Math.Sin(ang);
                float reach = 0.75f * FieldLightVolume.GridN * FieldLightVolume.VoxelOf(4);
                float prev = v.Level(cx, cy, 1f);
                for (float s = step; s <= reach; s += step)
                {
                    float x = cx + dx * s, y = cy + dy * s, l = v.Level(x, y, 1f);
                    if (Math.Floor(l) > Math.Floor(prev) && l == Math.Floor(l))
                    {
                        float xp = x - dx * step, yp = y - dy * step, u0, d0, u1, d1, un0, un1;
                        int fe;
                        v.Read(xp, yp, z, prev, stored, out u0, out d0, out un0, out fe);
                        v.Read(x, y, z, l, stored, out u1, out d1, out un1, out fe);
                        Console.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "crossing at s {0:0.0} m ({1:0}, {2:0}): level {3:0.0000} -> {4:0.0000}; up {5:0.0000} -> {6:0.0000}; down {7:0.0000} -> {8:0.0000}; union {9:0.000} -> {10:0.000}",
                            s, x, y, prev, l, u0, u1, d0, d1, un0, un1));
                    }
                    prev = l;
                }
            }
            finally
            {
                restore();
            }
        }

        // FS14 phase D (4) THE EVIDENCE FOR ProjectedCoverMatchesTheMap: the test's three regions and random points (seed 41, 12 000 points),
        // per region the map's target (FieldWeatherMap, what the test compares with), the projected cover (24 heights, as the test), and the
        // footprint field's modulation m at the same points (its mean: what the map does not hold) with the local cover it implies,
        // Phi(LocalThreshold(f_T, m)) averaged (the calibration's mean over m is the map's only over the whole field).
        [TestMethod, TestCategory("Explore")]
        public void ExploreProjectedCoverEvidence()
        {
            Action restore = Apply(Env("FS14_LAW", "prod"));
            try
            {
                DensityFieldSlice f = Build(Env("FS14_LAW", "prod"));
                var r = new Random(41);
                var v = new float[4];
                var fp = new float[4];
                float clear;
                var regions = new[]
                {
                    new { Name = "cu_field", X = -70000f, Y = -70000f, S = 50000f, T = 0 },
                    new { Name = "cu_high", X = FieldWeatherMap.HighX - 6000f, Y = FieldWeatherMap.HighY - 6000f, S = 12000f, T = 0 },
                    new { Name = "sc_deck", X = FieldWeatherMap.DeckX - 12000f, Y = FieldWeatherMap.DeckY - 7000f, S = 14000f, T = 1 },
                };
                var lines = new System.Collections.Generic.List<string>();
                foreach (var reg in regions)
                {
                    FieldType t = f.Types[reg.T];
                    int hit = 0;
                    double target = 0, mSum = 0, localCover = 0;
                    const int n = 12000;
                    for (int i = 0; i < n; i++)
                    {
                        float x = (float)(reg.X + reg.S * r.NextDouble()), y = (float)(reg.Y + reg.S * r.NextDouble());
                        f.Map.Sample(x, y, v);
                        target += v[reg.T];
                        for (int k = 0; k < 24; k++)
                        {
                            float z = t.BaseM + (k + 0.5f) / 24f * (t.TopM - t.BaseM);
                            if (f.Sample(x, y, z, 0.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0.5f)
                            {
                                hit++;
                                break;
                            }
                        }
                        f.FootAtLod(t, x, y, 0f, fp);
                        mSum += fp[2];
                        localCover += FootprintField.Phi(DensityFieldSlice.LocalThreshold(t.ThresholdCoverOf(v[reg.T], 0.5f), fp[2]));
                    }
                    lines.Add(string.Format(CultureInfo.InvariantCulture,
                        "{0}: map target {1:0.0000} projected {2:0.0000} (d {3:+0.0000;-0.0000}) | modulation mean m {4:+0.000;-0.000} | mean local threshold cover "
                        + "Phi(g_f(m)) {5:0.0000}", reg.Name, target / n, hit / (double)n, hit / (double)n - target / n, mSum / n, localCover / n));
                }
                foreach (string l in lines) Console.WriteLine(l);
                File.WriteAllLines(Path.Combine(Fs12Explore.Out, Env("FS14_TAG", "pc") + "_projcover.txt"), lines);
            }
            finally
            {
                restore();
            }
        }

        private static long MipBytes(ushort[][] mips)
        {
            long b = 0;
            foreach (ushort[] m in mips) b += 2L * m.Length;
            return b;
        }

        // The CPU twin's per-render counters (FS14 (d): reads per sample).
        private struct Counters
        {
            internal long Dome, Size, Turret, BillowCalls, BillowReads;

            internal static Counters Of(DensityFieldSlice f)
            {
                return new Counters
                {
                    Dome = f.DomeCalls, Size = f.Foot.VertexFetches, Turret = f.TurretCalls, BillowCalls = f.Billow.TiledCalls,
                    BillowReads = f.Billow.TiledReads,
                };
            }

            internal void AppendDiff(Counters c0, string path)
            {
                File.AppendAllText(path, string.Format(CultureInfo.InvariantCulture,
                    "dome_calls {0} size_fetches {1} turret_calls {2} billow_calls {3} billow_reads {4}\n",
                    Dome - c0.Dome, Size - c0.Size, Turret - c0.Turret, BillowCalls - c0.BillowCalls, BillowReads - c0.BillowReads));
            }
        }

        // FS14 (c) THE ABSOLUTE FAR-ALBEDO CHECK, the model half: the Cu extinction of a block (FS14_ABLOCK m square at FS14_ADX m, 8 m
        // levels over the Cu layer, point samples at a 1 m footprint) as <tag>_vox.f32 (index (i nx + j) nz + k: x, y, z; the photon trace's
        // beta[ix, iy, iz]) + .txt, and nadir renders of the block's centre from 100 km (FS14_ACROP px square at the image centre): as built
        // (sun + sky), sun only, sun only with the FS12 chord (no union division).
        [TestMethod, TestCategory("Explore")]
        public void ExploreFarAlbedo()
        {
            string law = Env("FS14_LAW", "prod"), tag = Env("FS14_TAG", "alb") + "_" + law;
            Action restore = Apply(law);
            float keepSky = Fs12Explore.SkyGain;
            try
            {
                DensityFieldSlice f = Build(law);
                FieldType cu = f.Types[0];
                float cx = float.Parse(Env("FS14_ACX", "-10000"), CultureInfo.InvariantCulture), cy = float.Parse(Env("FS14_ACY", "0"), CultureInfo.InvariantCulture);
                float block = float.Parse(Env("FS14_ABLOCK", "6000"), CultureInfo.InvariantCulture), dx = float.Parse(Env("FS14_ADX", "20"), CultureInfo.InvariantCulture);
                float zb = cu.BaseM - DensityFieldSlice.LumpClamp * cu.BaseLumpM - 4f, zt = cu.TopM + 4f, dz = 8f;
                int n = (int)Math.Round(block / dx), nz = (int)Math.Ceiling((zt - zb) / dz);
                if (Env("FS14_AVOX", "1") == "1")
                {
                    var vox = new float[n * n * nz];
                    double colCovered = 0;
                    for (int i = 0; i < n; i++)
                        for (int j = 0; j < n; j++)
                        {
                            float tau = 0f;
                            for (int k = 0; k < nz; k++)
                            {
                                float clr;
                                ReDefinition.Atmospheres.MarchLibrary.CoverageSample s = f.Sample(cx - 0.5f * block + (i + 0.5f) * dx, cy - 0.5f * block + (j + 0.5f) * dx,
                                    zb + (k + 0.5f) * dz, 1f, 0f, 0f, 0f, 1f, 0f, out clr);
                                float b = s.CVol * s.K;
                                vox[(i * n + j) * nz + k] = b;
                                tau += b * dz;
                            }
                            colCovered += 1.0 - Math.Exp(-tau);
                        }
                    Fs11Explore.Write(Path.Combine(Fs12Explore.Out, tag + "_vox.f32"), vox);
                    File.WriteAllText(Path.Combine(Fs12Explore.Out, tag + "_vox.txt"), string.Format(CultureInfo.InvariantCulture,
                        "nx {0} ny {0} nz {1} dx {2} dz {3} zb {4:0.0} zt {5:0.0} block_alpha_mean {6:0.0000} cx {7} cy {8}\n",
                        n, nz, dx, dz, zb, zt, colCovered / ((double)n * n), cx, cy));
                }
                var cam = Fs12Explore.LocalCamera(cx, cy, 100000.0, 0.0, -89.5);
                int crop = int.Parse(Env("FS14_ACROP", "48"));
                int x0 = Fs11Explore.W / 2 - crop / 2, y0 = Fs11Explore.H / 2 - crop / 2;
                Fs12Explore.RenderCamera(tag + "_nadir_built", f, cam, x0, y0, crop, crop);
                Fs12Explore.SkyGain = 0f;
                Fs12Explore.RenderCamera(tag + "_nadir_sun", f, cam, x0, y0, crop, crop);
            }
            finally
            {
                restore();
                Fs12Explore.SkyGain = keepSky;
                Fs12Explore.UnionChordOff = false;
            }
        }

        // FS15 (3) THE SUN TRACE of single pixels (FS15_TRACE_VIEW, FS15_TRACE_PX "x:y,x:y"): each pixel rendered alone (1 x 1, one frame);
        // every J call's point and terms, then from the J with the largest sun term the sun ray through the map (Cu / Sc cover at the ray's
        // point) and the sharp field (c k at w 1 m) up to the highest layer top: where the map's cover changes along the sun ray and where the
        // sun's optical depth is collected. Output <FS12_OUT>/suntrace_<view>.txt.
        [TestMethod, TestCategory("Explore")]
        public void ExploreSunTrace()
        {
            string law = "prod", view = Env("FS15_TRACE_VIEW", "ground_up_high");
            Action restore = Apply(law);
            try
            {
                DensityFieldSlice f = Build(law);
                float sx, sy, sz;
                FieldSlicePoses.SunLocal(out sx, out sy, out sz);
                float top = 0f;
                foreach (FieldType t in f.Types) top = Math.Max(top, t.TopM);
                var sb = new System.Text.StringBuilder();
                sb.AppendFormat(CultureInfo.InvariantCulture, "sun {0:0.000} {1:0.000} {2:0.000}; layers:", sx, sy, sz);
                foreach (FieldType t in f.Types) sb.AppendFormat(CultureInfo.InvariantCulture, " [{0:0}-{1:0} m]", t.BaseM, t.TopM);
                sb.AppendLine();
                var map4 = new float[4];
                foreach (string px in Env("FS15_TRACE_PX", "420:940").Split(','))
                {
                    string[] p = px.Split(':');
                    int x = int.Parse(p[0]), y = int.Parse(p[1]);
                    var js = new List<float[]>();
                    Fs12Explore.JTrace = j => js.Add(j);
                    try { Fs12Explore.Render("trace_" + view, f, view, x, y, 1, 1, 1); }
                    finally { Fs12Explore.JTrace = null; }
                    sb.AppendFormat("pixel {0} {1}: {2} J calls\n", x, y, js.Count);
                    float[] best = null;
                    foreach (float[] j in js)
                    {
                        sb.AppendFormat(CultureInfo.InvariantCulture, "  J at ({0:0.0}, {1:0.0}, {2:0.0}) tau_s {3:0.00} tau_near {4:0.00} up {5:0.00} level {6:0.00} sun {7:0.000}\n",
                            j[0], j[1], j[2], j[3], j[4], j[5], j[6], j[7]);
                        if (best == null || j[7] > best[7]) best = j;
                    }
                    if (best == null) continue;
                    if (Env("FS15_VOXDIAG", "0") == "1") VoxelDiag(sb, f, js);
                    float tau = 0f, lastCu = -1f, lastSc = -1f;
                    for (float s = 0f; s < 20000f; s += 5f)
                    {
                        float qx = best[0] + sx * s, qy = best[1] + sy * s, qz = best[2] + sz * s;
                        if (qz > top + 10f) break;
                        f.Map.Sample(qx, qy, map4);
                        float clr;
                        var c = f.Sample(qx, qy, qz, 1f, 0f, 0f, 0f, 1f, 0f, out clr);
                        tau += c.CVol * c.K * 5f;
                        bool change = Math.Abs(map4[0] - lastCu) > 0.02f || Math.Abs(map4[1] - lastSc) > 0.02f;
                        if (change || ((int)s) % 100 == 0)
                            sb.AppendFormat(CultureInfo.InvariantCulture, "    s {0,6:0} ({1:0}, {2:0}, {3:0.0}) map cu {4:0.000} sc {5:0.000}  c {6:0.000}  tau {7:0.00}{8}\n",
                                s, qx, qy, qz, map4[0], map4[1], c.CVol, tau, change ? "  MAP CHANGE" : "");
                        lastCu = map4[0];
                        lastSc = map4[1];
                    }
                }
                File.WriteAllText(Path.Combine(Fs12Explore.Out, "suntrace_" + view + ".txt"), sb.ToString());
            }
            finally
            {
                restore();
            }
        }

        // FS15 R4 (1) THE FIELD ACROSS THE BLOCK EDGE: the sharp cover c (w FS15_EDGE_W, default 1 m) on an x / y grid at fixed heights
        // (FS15_EDGE "x0:x1:y0:y1:step:z1:z2..."), one character per point (' ' 0, '.' < 0.25, '+' < 0.75, '#' >= 0.75), x across.
        [TestMethod, TestCategory("Explore")]
        public void ExploreFieldEdge()
        {
            string law = "prod";
            Action restore = Apply(law);
            try
            {
                DensityFieldSlice f = Build(law);
                string[] p = Env("FS15_EDGE", "12020:12090:7640:7740:2:175:180").Split(':');
                float x0 = float.Parse(p[0], CultureInfo.InvariantCulture), x1 = float.Parse(p[1], CultureInfo.InvariantCulture);
                float y0 = float.Parse(p[2], CultureInfo.InvariantCulture), y1 = float.Parse(p[3], CultureInfo.InvariantCulture);
                float st = float.Parse(p[4], CultureInfo.InvariantCulture), w = float.Parse(Env("FS15_EDGE_W", "1"), CultureInfo.InvariantCulture);
                int mapCh = int.Parse(Env("FS15_EDGE_MAP", "-1"));
                var map4 = new float[4];
                var sb = new System.Text.StringBuilder();
                for (int zi = 5; zi < p.Length; zi++)
                {
                    float z = float.Parse(p[zi], CultureInfo.InvariantCulture);
                    sb.AppendFormat(CultureInfo.InvariantCulture, "z {0} w {1}: x {2}..{3} step {4} across, y {5}..{6} down\n", z, w, x0, x1, st, y1, y0);
                    for (float y = y1; y >= y0; y -= st)
                    {
                        sb.AppendFormat(CultureInfo.InvariantCulture, "{0,7:0} |", y);
                        for (float x = x0; x <= x1; x += st)
                        {
                            float clr, cv;
                            if (mapCh >= 0)
                            {
                                f.Map.Sample(x, y, map4);
                                cv = map4[mapCh];
                            }
                            else cv = f.Sample(x, y, z, w, 0f, 0f, 0f, 1f, 0f, out clr).CVol;
                            sb.Append(Env("FS15_EDGE_DIGITS", "0") == "1" ? (cv <= 0f ? ' ' : (char)('0' + Math.Min(9, (int)(cv * 10f))))
                                : cv <= 0f ? ' ' : cv < 0.25f ? '.' : cv < 0.75f ? '+' : '#');
                        }
                        sb.AppendLine("|");
                    }
                }
                File.WriteAllText(Path.Combine(Fs12Explore.Out, "fieldedge.txt"), sb.ToString());
            }
            finally
            {
                restore();
            }
        }

        // FS15 R4 (1) the light volume at the J points' read points q = J + l ln: the cascade-1 voxel indices, the 8 stored up values of the
        // trilinear read, a 9 x 9 x 1 patch of stored up around q, and the up fill march of the voxel below q (taps: point, footprint, c, k).
        private static void VoxelDiag(System.Text.StringBuilder sb, DensityFieldSlice f, List<float[]> js)
        {
            FieldLightVolume v = Fs12Explore.LastVolume;
            Func<int, int, int, int, float[]> st = Fs12Explore.LastStored;
            FieldLight.Cover cover = FieldLight.FieldCover(f);
            const int c = 1;
            float vox = FieldLightVolume.VoxelOf(c);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  volume: zBase {0:0.0} zTop {1:0.0} dz {2:0.00} c1 voxel {3:0.00} origin ({4:0.0}, {5:0.0}) l ({6:0.000}, {7:0.000}, {8:0.000})\n",
                v.ZBaseM, v.ZTopM, v.DzM, vox, v.OriginX[c], v.OriginY[c], v.LightX, v.LightY, v.LightZ);
            float[] jj = js[js.Count / 2];
            float ln = FieldLight.NearLength(v, jj[0], jj[1], jj[2], 0f);
            float qx = jj[0] + v.LightX * ln, qy = jj[1] + v.LightY * ln, qz = jj[2] + v.LightZ * ln;
            float gx = (qx - v.OriginX[c]) / vox - 0.5f, gy = (qy - v.OriginY[c]) / vox - 0.5f, gz = (qz - v.ZBaseM) / v.DzM - 0.5f;
            int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy), k0 = (int)Math.Floor(gz);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  mid J: ln {0:0.0} q ({1:0.0}, {2:0.0}, {3:0.0}) grid ({4:0.00}, {5:0.00}, {6:0.00})\n", ln, qx, qy, qz, gx, gy, gz);
            for (int dk = 0; dk < 2; dk++)
            {
                sb.AppendFormat("  stored up, k {0}, rows j {1}..{2} (top = high j), cols i {3}..{4}:\n", k0 + dk, j0 - 4, j0 + 4, i0 - 4, i0 + 4);
                for (int j = j0 + 4; j >= j0 - 4; j--)
                {
                    sb.Append("   ");
                    for (int i = i0 - 4; i <= i0 + 4; i++)
                        sb.AppendFormat(CultureInfo.InvariantCulture, " {0,6:0.00}", FieldLightVolume.Decode(st(c, i, j, k0 + dk)[0]));
                    sb.AppendLine();
                }
            }
            // the up fill of voxel (i0, j0, k0) and its +1 neighbours: every tap
            for (int di = 0; di < 2; di++)
            for (int dj = 0; dj < 2; dj++)
            {
                int i = i0 + di, j = j0 + dj;
                float x, y, z;
                v.VoxelCentre(c, i, j, k0, out x, out y, out z);
                float foot = v.FillFootM(c, x, y);
                float stepM = Math.Min(foot, FieldLightVolume.FillSlices * v.DzM / FieldLight.Mu0(v.LightZ));
                float path = FieldLight.PathUpM(v.ZTopM, z, v.LightZ);
                int n = Math.Min(FieldLightVolume.FillTapsMax, Math.Max(1, (int)Math.Ceiling(path / stepM)));
                float len = path / n, w = Math.Max(foot, 0.5f * len);
                sb.AppendFormat(CultureInfo.InvariantCulture, "  fill up voxel ({0}, {1}, {2}) centre ({3:0.0}, {4:0.0}, {5:0.0}) foot {6:0.0} path {7:0.0} n {8} w {9:0.0} stored {10:0.000}\n",
                    i, j, k0, x, y, z, foot, path, n, w, FieldLightVolume.Decode(st(c, i, j, k0)[0]));
                DensityFieldSlice.FillQuery = true;
                try
                {
                    for (int t = 0; t < n; t++)
                    {
                        float m = (t + 0.5f) * len, k, beta, k1, b1;
                        float px = x + v.LightX * m, py = y + v.LightY * m, pz = z + v.LightZ * m;
                        float cv = cover(px, py, pz, w, 0f, out k, out beta);
                        float c1 = cover(px, py, pz, 1f, 0f, out k1, out b1);
                        sb.AppendFormat(CultureInfo.InvariantCulture, "    tap {0} ({1:0.0}, {2:0.0}, {3:0.0}) c {4:0.000} k {5:0.0000} beta {6:0.00} | sharp c {7:0.000} k {8:0.0000}\n",
                            t, px, py, pz, cv, k, beta, c1, k1);
                    }
                }
                finally
                {
                    DensityFieldSlice.FillQuery = false;
                }
            }
        }
    }
}
