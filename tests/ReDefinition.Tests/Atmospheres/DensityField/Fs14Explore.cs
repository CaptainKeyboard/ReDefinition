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
            bool keepModTex = FootprintField.ModTextureOn, keepSpline = FootprintField.SizeUpsampleBSpline;
            int keepBoxJ = FootprintField.SizeBoxJMin;
            FootprintField.ModTextureOn = Env("FS14_MODTEX", FootprintField.ModTextureOn ? "1" : "0") == "1";
            FootprintField.SizeBoxJMin = int.Parse(Env("FS14_BOXJ", FootprintField.SizeBoxJMin.ToString(CultureInfo.InvariantCulture)), CultureInfo.InvariantCulture);
            FootprintField.SizeUpsampleBSpline = Env("FS14_BSPLINE", FootprintField.SizeUpsampleBSpline ? "1" : "0") == "1";
            return () =>
            {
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

        internal static DensityFieldSlice Build(string law)
        {
            DensityFieldSlice f = DensityFieldSlice.Build(Fs13Explore.Stub(Fs13Explore.Sheet("prod")));
            if (law == "fs13") f.BillowTiledOctaves = 4;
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
                    Fs12Explore.Render(t, f, p[0], x0, y0, w, h, int.Parse(Env("FS14_FRAMES", "1")));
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
    }
}
