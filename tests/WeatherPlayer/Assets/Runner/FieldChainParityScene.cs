using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField.Chain;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Atmospheres.WeatherState;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // GPF-1 item 2 THE CHAIN'S GPU == CPU PARITY (DESIGN-GPU-FIELD rev 2 11 "pack, bake and inline blend on 4 096 texels incl. gutters, face
    // edges, corners"): the game's generator (GeneratorI1Host, natural weather, seed 0x5EED, -fcOvercast 1 the k20 overcast force) runs to a
    // bracket at -fcUt (+ -fcAlpha of a keyframe step); then
    //   PACK: the regime pass's packed state (FieldChainState) of both keyframes against FieldChainState.Pack of the same keyframes' I1
    //     records, every texel: fc.pack.<field>.differ (bitwise; deck base / top may differ in the last half bit if the compiler reorders
    //     the weighted sum: fc.pack.deck_base.max_ulp), bar 0 for the byte and copied-half fields;
    //   BAKE: FieldChainGpu bakes the bracket at the weather UT (one face per dispatch, timed: fc.bake.face_ms median / max), level 0 read
    //     back and compared with FieldChainBake.Texel (double) over the GPU's own packed state at 4 096 texels: 3 072 random, 512 in the
    //     gutters, 256 on face edges, the 24 corners' neighbourhoods: fc.bake.<channel>.max / mean / share_above;
    //   LEVELS: level 1 and level 3 against the box mean of the level below (read back): fc.mip<l>.max (premultiplied heights and covers).
    // [CLAUDE] bars: covers |GPU - CPU| <= 0.004 (half 0.0005 at 1, float vs double positions, one texel's cover change times 1e-3 texel
    // of shift difference) for 99.9 % of texels; premultiplied heights <= 2 m + 0.002 x |height|; level box means <= 0.002 / 2 m.
    // -mode scene -scene field-chain-parity -terrainDir <folder> [-fcUt u] [-fcAlpha a] [-fcOvercast 0|1]. Table field-chain-parity.txt.
    [WeatherScene("field-chain-parity")]
    public sealed class FieldChainParityScene : WeatherSceneBase
    {
        private const double KerbinYear = 9203544.6;
        private const ulong Seed = 0x5EEDUL;
        private const int MarkStart = 101, MarkEnd = 102;
        // [CLAUDE] the bars (see the header)
        private const double CoverBar = 0.004, HeightBarM = 2.0, HeightBarRel = 0.002, ShareBar = 0.001, MipBar = 0.002, MipBarM = 2.0;

        private static double ArgD(string name, double dflt)
        {
            double v;
            string s = WeatherPass.Argument(name);
            return s != null && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : dflt;
        }

        private static string Fs(double v, string f = "0.00000")
        {
            return double.IsNaN(v) ? "-" : v.ToString(f, CultureInfo.InvariantCulture);
        }

        public override IEnumerator Run()
        {
            var table = new List<string>();
            ComputeShader rdfCs = Resources.Load<ComputeShader>(RdfGridGpu.ComputeName);
            ComputeShader regCs = Resources.Load<ComputeShader>(RegimeI1Gpu.ComputeName);
            ComputeShader chainCs = Resources.Load<ComputeShader>(FieldChainGpu.ComputeName);
            Sink.Flag("fc.compute_loaded", rdfCs != null && regCs != null && chainCs != null);
            if (rdfCs == null || regCs == null || chainCs == null) yield break;
            ScaleSheet sheet = ScaleSheet.ForHomeBody(S0FieldQueryCostScene.HomeRadiusM, S0FieldQueryCostScene.HomeSiderealDayS, true, true,
                S0FieldQueryCostScene.HomeSurfacePressureKpa, ScaleSheet.ProductVariant);
            TerrainRaster raster = P20SceneCommon.Raster(sheet);
            Sink.Info("fc.raster_loaded", raster != null ? 1 : 0);
            var body = new SkeletonBody(sheet, S0FieldQueryCostScene.HomeRadiusM, 0.0, KerbinYear, Seed, raster, true, P20SceneCommon.HomeWeather(sheet));
            float lv = CoverUnion.DecorrelationLengthM(sheet);
            WeatherLattice lattice = body.Lattice;
            double u0 = ArgD("-fcUt", 12445200.0), alphaArg = Math.Max(0.0, Math.Min(0.999, ArgD("-fcAlpha", 0.37)));
            double weatherUt = Math.Floor(u0 / lattice.KeyframeSeconds) * lattice.KeyframeSeconds + alphaArg * lattice.KeyframeSeconds;
            Sink.Info("fc.weather_ut", weatherUt);
            bool timer = WeatherGpuTimer.Start();
            using (var host = new GeneratorI1Host(rdfCs, regCs, body, lv))
            using (var chain = new FieldChainGpu(chainCs, L0Cube.N))
            {
                if (ArgD("-fcOvercast", 0) > 0.5)
                {
                    var force = new I11Force
                    {
                        Kind = I11RegimeKind.NsSc, LatRad = StubPlace.LatitudeDeg * Math.PI / 180.0, LonRad = StubPlace.LongitudeDeg * Math.PI / 180.0,
                        RadiusM = 400000.0 / I11Force.EdgeShare, Ut0 = 0.0, Ut1 = double.NaN, Cover = 1.0,
                    };
                    var sk = new ReDefinition.Atmospheres.Skeleton.Skeleton(body);
                    force.Solve(sk, sk.At(weatherUt), lv);
                    host.Forces = new[] { force };
                }
                var t = new TimeRecord { WeatherUt = weatherUt, RateClass = RateClass.R0, PrefetchClass = RateClass.R0 };
                var w = System.Diagnostics.Stopwatch.StartNew();
                int a = -1, b = -1;
                double alpha = 0.0;
                while (w.Elapsed.TotalMinutes < 30.0 && !host.TryBracket(weatherUt, out a, out b, out alpha))
                {
                    host.Frame(t);
                    yield return null;
                }
                bool bracket = host.TryBracket(weatherUt, out a, out b, out alpha);
                Sink.Flag("fc.bracket", bracket);
                Sink.Info("fc.s_to_bracket", w.Elapsed.TotalSeconds);
                if (!bracket) yield break;
                double ta = host.KeyUtOf(a), tb = host.KeyUtOf(b);
                int n = L0Cube.Count;

                // ---- PACK parity (every texel of both keyframes)
                var packA = new uint[4 * n];
                var packB = new uint[4 * n];
                host.Regime.Packed(a).GetData(packA);
                host.Regime.Packed(b).GetData(packB);
                var words = new uint[I1Layout.KeyframeBytes() / 4];
                var raw = new byte[I1Layout.KeyframeBytes()];
                var cpu = new uint[4 * n];
                string[] names = { "cu", "deck", "total", "cu_base", "deck_base", "deck_top", "precip", "u_p", "v_p" };
                var differ = new long[names.Length];
                int deckUlp = 0;
                foreach (int buf in new[] { a, b })
                {
                    host.I1(buf).GetData(words);
                    Buffer.BlockCopy(words, 0, raw, 0, raw.Length);
                    for (int i = 0; i < n; i++) FieldChainState.Pack(raw, i, cpu);
                    uint[] gpu = buf == a ? packA : packB;
                    for (int i = 0; i < n; i++)
                    {
                        uint[] g = { gpu[4 * i] & 0xff, (gpu[4 * i] >> 8) & 0xff, (gpu[4 * i] >> 16) & 0xff, gpu[4 * i + 1] & 0xffff, gpu[4 * i + 1] >> 16,
                            gpu[4 * i + 2] & 0xffff, gpu[4 * i + 2] >> 16, gpu[4 * i + 3] & 0xffff, gpu[4 * i + 3] >> 16 };
                        uint[] c = { cpu[4 * i] & 0xff, (cpu[4 * i] >> 8) & 0xff, (cpu[4 * i] >> 16) & 0xff, cpu[4 * i + 1] & 0xffff, cpu[4 * i + 1] >> 16,
                            cpu[4 * i + 2] & 0xffff, cpu[4 * i + 2] >> 16, cpu[4 * i + 3] & 0xffff, cpu[4 * i + 3] >> 16 };
                        for (int k = 0; k < names.Length; k++)
                        {
                            if (g[k] == c[k]) continue;
                            differ[k]++;
                            if (k == 4 || k == 5) deckUlp = Math.Max(deckUlp, Math.Abs((int)g[k] - (int)c[k]));
                        }
                        if (gpu[4 * i] >> 24 != 0) differ[0]++;
                    }
                }
                string pl = "pack (2 x " + n + " texels, bitwise differ):";
                for (int k = 0; k < names.Length; k++)
                {
                    bool exact = k != 4 && k != 5;
                    if (exact) Sink.AtMost("fc.pack." + names[k] + ".differ", differ[k], 0);
                    else Sink.Info("fc.pack." + names[k] + ".differ", differ[k]);
                    pl += " " + names[k] + " " + differ[k];
                }
                Sink.AtMost("fc.pack.deck.max_ulp", deckUlp, 1);
                table.Add(pl + "; deck base/top max ulp " + deckUlp);

                // ---- BAKE (one face per dispatch, timed)
                var faceMs = new List<double>();
                var seg = new float[8];
                if (timer)
                {
                    chain.BeforeDispatch = cb => WeatherGpuTimer.Mark(cb, MarkStart);
                    chain.AfterDispatch = cb => WeatherGpuTimer.Mark(cb, MarkEnd);
                }
                // GPF-1 item 4: the terrain chain from the raster (uploaded), so the bake runs the lift pass too
                FieldTerrainChain ground = null;
                Texture2DArray terrTex = null;
                if (raster != null && raster.Heights != null && raster.HEff != null)
                {
                    ground = FieldTerrainChain.FromRasters(L0Cube.N, raster.Heights, raster.HEff, raster.Ocean);
                    terrTex = FieldChainBinding.UploadTerrain(ground, false)[0];
                    chain.SetTerrain(terrTex, LiftP.Packed());
                }
                Sink.Flag("fc.terrain_chain", ground != null);
                var liftMs = new List<double>();
                chain.Begin(host.Regime.Packed(a), host.Regime.Packed(b), L0Cube.N, ta, tb, weatherUt, body.RadiusM);
                int steps = 0;
                while (chain.Baking)
                {
                    bool did = chain.Step();
                    yield return null;
                    yield return null;
                    float tot;
                    int frame;
                    if (did && timer && WeatherGpuTimer.Read(seg, out tot, out frame) && seg[0] >= 0f) (steps < 6 ? faceMs : liftMs).Add(seg[0]);
                    if (did) steps++;
                }
                Sink.Info("fc.lift.steps", steps - 6);
                liftMs.Sort();
                Sink.Info("fc.lift.step_ms_max", liftMs.Count > 0 ? liftMs[liftMs.Count - 1] : double.NaN);
                double liftSum = 0.0;
                foreach (double m in liftMs) liftSum += m;
                Sink.Info("fc.lift.total_ms", liftSum);
                chain.BeforeDispatch = chain.AfterDispatch = null;
                // D-GF-28: the finished bake waits for its swap (the game's clock); here it is shown at once
                if (chain.Done) chain.Swap(true);
                Sink.Flag("fc.bake.ready", chain.Ready);
                // D-GF-136: a failed lift top read drops the bake (no front): nothing to compare
                if (!chain.Ready) yield break;
                faceMs.Sort();
                Sink.Info("fc.bake.face_ms_median", faceMs.Count > 0 ? faceMs[faceMs.Count / 2] : double.NaN);
                Sink.Info("fc.bake.face_ms_max", faceMs.Count > 0 ? faceMs[faceMs.Count - 1] : double.NaN);
                Sink.Info("fc.bake.faces_timed", faceMs.Count);
                // the levels read back (RGBAHalf; per slice)
                int size = chain.Size;
                var cover = new float[FieldChainBake.Levels][];
                var height = new float[FieldChainBake.Levels][];
                foreach (int l in new[] { 0, 1, 2, 3 })
                {
                    float[] cv = null, ht = null;
                    IEnumerator rc = ReadLevel(chain.NewerCover, l, size >> l, x => cv = x);
                    while (rc.MoveNext()) yield return rc.Current;
                    IEnumerator rh = ReadLevel(chain.NewerHeight, l, size >> l, x => ht = x);
                    while (rh.MoveNext()) yield return rh.Current;
                    cover[l] = cv;
                    height[l] = ht;
                }
                Sink.Flag("fc.readback", cover[0] != null && height[0] != null);
                if (cover[0] == null || height[0] == null) yield break;

                // the CPU bake at 4 096 texels over the GPU's packed state
                var fa = new FieldChainBake.Fields(packA, L0Cube.N);
                var fb = new FieldChainBake.Fields(packB, L0Cube.N);
                var pts = Points(size, L0Cube.N);
                var cc = new double[4];
                var ch = new double[4];
                var cmax = new double[4];
                var cmean = new double[4];
                var hmax = new double[3];
                var hmean = new double[3];
                int cOver = 0, hOver = 0;
                double dkA = tb - ta;
                foreach (int[] p in pts)
                {
                    int face = p[0], i = p[1], j = p[2];
                    FieldChainBake.Texel(fa, fb, alpha, alpha * dkA, (1.0 - alpha) * dkA, body.RadiusM, L0Cube.N, face, i, j, cc, ch);
                    int o = ((face * size + j) * size + i) * 4;
                    bool over = false;
                    for (int k = 0; k < 4; k++)
                    {
                        double d = Math.Abs(cover[0][o + k] - cc[k]);
                        cmax[k] = Math.Max(cmax[k], d);
                        cmean[k] += d / pts.Count;
                        if (k < 3 && d > CoverBar) over = true;
                    }
                    if (over) cOver++;
                    bool hov = false;
                    for (int k = 0; k < 3; k++)
                    {
                        double d = Math.Abs(height[0][o + k] - ch[k]);
                        hmax[k] = Math.Max(hmax[k], d);
                        hmean[k] += d / pts.Count;
                        if (d > HeightBarM + HeightBarRel * Math.Abs(ch[k])) hov = true;
                    }
                    if (hov) hOver++;
                }
                string[] cn = { "cu", "deck", "total", "precip" };
                for (int k = 0; k < 4; k++)
                {
                    Sink.Info("fc.bake." + cn[k] + ".max", cmax[k]);
                    Sink.Info("fc.bake." + cn[k] + ".mean", cmean[k]);
                }
                string[] hn = { "cu_base_x_cu", "deck_base_x_deck", "deck_top_x_deck" };
                for (int k = 0; k < 3; k++)
                {
                    Sink.Info("fc.bake." + hn[k] + ".max_m", hmax[k]);
                    Sink.Info("fc.bake." + hn[k] + ".mean_m", hmean[k]);
                }
                Sink.AtMost("fc.bake.cover.share_above", cOver / (double)pts.Count, ShareBar);
                Sink.AtMost("fc.bake.height.share_above", hOver / (double)pts.Count, ShareBar);
                table.Add("bake (" + pts.Count + " texels, level 0 " + size + "^2 x 6, alpha " + Fs(alpha, "0.000") + "): cover max " + Fs(cmax[0]) + " / "
                          + Fs(cmax[1]) + " / " + Fs(cmax[2]) + ", above " + CoverBar + ": " + cOver + "; heights max m " + Fs(hmax[0], "0.00") + " / "
                          + Fs(hmax[1], "0.00") + " / " + Fs(hmax[2], "0.00") + ", above bar: " + hOver + "; face ms median "
                          + (faceMs.Count > 0 ? Fs(faceMs[faceMs.Count / 2], "0.000") : "-"));

                // ---- LEVELS: level l against the box mean of level l - 1
                foreach (int l in new[] { 1, 3 })
                {
                    if (cover[l] == null || cover[l - 1] == null) continue;
                    int sl = size >> l, sp = size >> (l - 1);
                    double mc = 0.0, mh = 0.0;
                    for (int face = 0; face < 6; face++)
                        for (int j = 0; j < sl; j++)
                            for (int i = 0; i < sl; i++)
                                for (int k = 0; k < 4; k++)
                                {
                                    double bc = 0.0, bh = 0.0;
                                    for (int q = 0; q < 4; q++)
                                    {
                                        int po = ((face * sp + 2 * j + (q >> 1)) * sp + 2 * i + (q & 1)) * 4 + k;
                                        bc += 0.25 * cover[l - 1][po];
                                        bh += 0.25 * height[l - 1][po];
                                    }
                                    int oo = ((face * sl + j) * sl + i) * 4 + k;
                                    // channel 3 is the precip rate (up to ~5 mm/h): judged relative to its value (half ulp 0.0039 at 4-8)
                                    double dc = Math.Abs(cover[l][oo] - bc);
                                    mc = Math.Max(mc, k < 3 ? dc : dc / Math.Max(1.0, Math.Abs(bc)));
                                    if (k < 3) mh = Math.Max(mh, Math.Abs(height[l][oo] - bh) - MipBarM);
                                }
                    Sink.AtMost("fc.mip" + l + ".cover_max", mc, MipBar);
                    Sink.AtMost("fc.mip" + l + ".height_excess_m", Math.Max(0.0, mh), 0.0);
                    table.Add("level " + l + " against the box of level " + (l - 1) + ": cover max " + Fs(mc) + ", height excess over " + MipBarM + " m " + Fs(Math.Max(0.0, mh), "0.00"));
                }
                Sink.Info("fc.vram_mb", chain.Bytes / 1048576.0);

                // ---- LIFT (GPF-1 item 4): the GPU lift pass against its CPU twin (FieldTerrainChain.BakeLift) on the GPU's own read-back
                // cover / height levels, every texel of every level; the readback's largest lift against the twin's
                if (ground != null)
                {
                    var cBits = new ushort[FieldChainBake.Levels][];
                    var hBits = new ushort[FieldChainBake.Levels][];
                    var lBits = new ushort[FieldChainBake.Levels][];
                    for (int l = 0; l < FieldChainBake.Levels; l++)
                    {
                        int l2 = l;
                        IEnumerator r1 = ReadBits(chain.NewerCover, l, size >> l, 4, TextureFormat.RGBAHalf, x => cBits[l2] = x);
                        while (r1.MoveNext()) yield return r1.Current;
                        IEnumerator r2 = ReadBits(chain.NewerHeight, l, size >> l, 4, TextureFormat.RGBAHalf, x => hBits[l2] = x);
                        while (r2.MoveNext()) yield return r2.Current;
                        // D-GF-28: the lift chain is RG (the lift, the types' offset spread). D-GF-136: the texture through NewerLift (the
                        // product reads only the top's maxima from a buffer; fc.lift.front_lifted says whether it counts as lifted)
                        IEnumerator r3 = ReadBits(chain.NewerLift, l, size >> l, 2, TextureFormat.RGHalf, x => lBits[l2] = x);
                        while (r3.MoveNext()) yield return r3.Current;
                    }
                    bool got = true;
                    for (int l = 0; l < FieldChainBake.Levels; l++) got &= cBits[l] != null && hBits[l] != null && lBits[l] != null;
                    Sink.Flag("fc.lift.readback", got);
                    Sink.Flag("fc.lift.front_lifted", chain.Lift != null);
                    Sink.Info("fc.lift.readback_failures", chain.LiftReadbackFailures);
                    if (got)
                    {
                        FieldChainRead twin = FieldChainRead.FromTexels(L0Cube.N, cBits, hBits);
                        ground.BakeLift(twin, LiftP);
                        long over = 0, lifted = 0, total = 0, overS = 0, atStep = 0;
                        double maxD = 0.0, maxDS = 0.0;
                        var diffs = new List<float>();
                        for (int l = 0; l < FieldChainBake.Levels; l++)
                            for (int k = 0; k < ground.Lift[l].Length; k++)
                            {
                                float gv = Mathf.HalfToFloat(lBits[l][2 * k]), cv = ReDefinition.Atmospheres.FieldQuery.HalfPrecision.FromBits(ground.Lift[l][k]);
                                double d = Math.Abs(gv - cv);
                                maxD = Math.Max(maxD, d);
                                diffs.Add((float)d);
                                if (d > LiftBarM + LiftBarRel * Math.Abs(cv))
                                {
                                    if (AtLiftStep(l, k, size >> l, gv, cBits[l], hBits[l], ground)) atStep++;
                                    else over++;
                                }
                                if (cv > 0f) lifted++;
                                total++;
                                float gs = Mathf.HalfToFloat(lBits[l][2 * k + 1]), cs = ReDefinition.Atmospheres.FieldQuery.HalfPrecision.FromBits(ground.Spread[l][k]);
                                double ds = Math.Abs(gs - cs);
                                maxDS = Math.Max(maxDS, ds);
                                if (ds > LiftBarM + LiftBarRel * Math.Abs(cs)) overS++;
                            }
                        Sink.AtMost("fc.lift.texels_above_bar", over, 0);
                        // texels above the bar that are proven to sit at LiftType's step at shift = 0 (AtLiftStep; logged one by one)
                        Sink.Info("fc.lift.texels_at_step", atStep);
                        // D-GF-28: the types' offset spread against its twin, and the largest from the readback against the twin's
                        Sink.AtMost("fc.spread.texels_above_bar", overS, 0);
                        Sink.Info("fc.spread.max_diff_m", maxDS);
                        Sink.Info("fc.spread.max_m_gpu", chain.SpreadMaxM);
                        Sink.Info("fc.spread.max_m_cpu", ground.SpreadMaxM);
                        Sink.AtMost("fc.spread.max_m_diff", Math.Abs(chain.SpreadMaxM - ground.SpreadMaxM), LiftBarM + LiftBarRel * ground.SpreadMaxM);
                        Sink.Info("fc.lift.max_diff_m", maxD);
                        diffs.Sort();
                        Sink.Info("fc.lift.p99_diff_m", diffs.Count > 0 ? diffs[(int)(0.99 * (diffs.Count - 1))] : double.NaN);
                        Sink.Info("fc.lift.lifted_share", lifted / (double)total);
                        Sink.Info("fc.lift.max_m_gpu", chain.LiftMaxM);
                        Sink.Info("fc.lift.max_m_cpu", ground.LiftMaxM);
                        Sink.AtMost("fc.lift.max_m_diff", Math.Abs(chain.LiftMaxM - ground.LiftMaxM), LiftBarM + LiftBarRel * ground.LiftMaxM);
                        table.Add("lift (" + total + " texels, 6 levels): above bar " + over + ", max diff " + Fs(maxD, "0.00") + " m, lifted share "
                                  + Fs(lifted / (double)total, "0.000") + ", largest lift GPU " + Fs(chain.LiftMaxM, "0.0") + " / CPU " + Fs(ground.LiftMaxM, "0.0")
                                  + " m; lift steps " + (steps - 6) + ", total " + Fs(liftSum, "0.000") + " ms");

                        // ---- D-GF-28 / GPF-1-CODE-CHECK F3: a SECOND bake at another blend (the union lift against a different partner: the
                        // first bake, now the newer front) and the shown pair's MIX at w = MixW, both against their CPU twins on the GPU's own
                        // read-back states
                        double ut2 = ta + (weatherUt - ta < 0.5 * (tb - ta) ? 0.8 : 0.2) * (tb - ta);
                        chain.Begin(host.Regime.Packed(a), host.Regime.Packed(b), L0Cube.N, ta, tb, ut2, body.RadiusM);
                        while (chain.Baking)
                        {
                            chain.Step();
                            yield return null;
                        }
                        Sink.Flag("fc.union.done", chain.Done);
                        if (!chain.Done) yield break;
                        chain.Swap(false);
                        var c2 = new ushort[FieldChainBake.Levels][];
                        var h2 = new ushort[FieldChainBake.Levels][];
                        var l2Bits = new ushort[FieldChainBake.Levels][];
                        var sc = new ushort[FieldChainBake.Levels][];
                        var sh = new ushort[FieldChainBake.Levels][];
                        chain.Mix(MixW);
                        yield return null;
                        for (int l = 0; l < FieldChainBake.Levels; l++)
                        {
                            int l3 = l;
                            IEnumerator q1 = ReadBits(chain.NewerCover, l, size >> l, 4, TextureFormat.RGBAHalf, x => c2[l3] = x);
                            while (q1.MoveNext()) yield return q1.Current;
                            IEnumerator q2 = ReadBits(chain.NewerHeight, l, size >> l, 4, TextureFormat.RGBAHalf, x => h2[l3] = x);
                            while (q2.MoveNext()) yield return q2.Current;
                            IEnumerator q3 = ReadBits(chain.NewerLift, l, size >> l, 2, TextureFormat.RGHalf, x => l2Bits[l3] = x);
                            while (q3.MoveNext()) yield return q3.Current;
                            IEnumerator q4 = ReadBits(chain.Cover, l, size >> l, 4, TextureFormat.RGBAHalf, x => sc[l3] = x);
                            while (q4.MoveNext()) yield return q4.Current;
                            IEnumerator q5 = ReadBits(chain.Height, l, size >> l, 4, TextureFormat.RGBAHalf, x => sh[l3] = x);
                            while (q5.MoveNext()) yield return q5.Current;
                        }
                        bool got2 = true;
                        for (int l = 0; l < FieldChainBake.Levels; l++) got2 &= c2[l] != null && h2[l] != null && l2Bits[l] != null && sc[l] != null && sh[l] != null;
                        Sink.Flag("fc.union.readback", got2);
                        if (got2)
                        {
                            FieldChainRead second = FieldChainRead.FromTexels(L0Cube.N, c2, h2);
                            // the union twin: the second bake with the first (the older front) as its partner
                            ground.BakeLift(second, LiftP, twin);
                            long overU = 0, overM = 0, totalU = 0, totalM = 0;
                            double maxU = 0.0, maxM = 0.0;
                            string worst = "";
                            for (int l = 0; l < FieldChainBake.Levels; l++)
                            {
                                for (int k = 0; k < ground.Lift[l].Length; k++)
                                {
                                    float gv = Mathf.HalfToFloat(l2Bits[l][2 * k]), cv = ReDefinition.Atmospheres.FieldQuery.HalfPrecision.FromBits(ground.Lift[l][k]);
                                    double d = Math.Abs(gv - cv);
                                    maxU = Math.Max(maxU, d);
                                    if (d > LiftBarM + LiftBarRel * Math.Abs(cv)) overU++;
                                    totalU++;
                                }
                                // the mix twin per texel (half in, half out): the GPU's float lerp rounds once more than the twin's
                                for (int k = 0; k < sc[l].Length; k++)
                                {
                                    float tc = FieldChainMix.Texel(Mathf.HalfToFloat(cBits[l][k]), Mathf.HalfToFloat(c2[l][k]), MixW);
                                    float th = FieldChainMix.Texel(Mathf.HalfToFloat(hBits[l][k]), Mathf.HalfToFloat(h2[l][k]), MixW);
                                    double dc = Math.Abs(Mathf.HalfToFloat(sc[l][k]) - tc), dh = Math.Abs(Mathf.HalfToFloat(sh[l][k]) - th);
                                    // every channel relative to max(1, |value|): channel 3 of the cover is the precip rate (not in [0, 1])
                                    double rel = Math.Max(dc / Math.Max(1.0, Math.Abs(tc)), dh / Math.Max(1.0, Math.Abs(th)));
                                    if (rel > maxM)
                                        worst = "level " + l + " texel " + (k / 4) + " ch " + (k % 4) + ": older c " + Mathf.HalfToFloat(cBits[l][k]) + " h "
                                                + Mathf.HalfToFloat(hBits[l][k]) + ", newer c " + Mathf.HalfToFloat(c2[l][k]) + " h " + Mathf.HalfToFloat(h2[l][k])
                                                + ", shown c " + Mathf.HalfToFloat(sc[l][k]) + " h " + Mathf.HalfToFloat(sh[l][k]) + ", twin c " + tc + " h " + th;
                                    maxM = Math.Max(maxM, rel);
                                    if (rel > MixBar) overM++;
                                    totalM++;
                                }
                            }
                            Sink.AtMost("fc.union.texels_above_bar", overU, 0);
                            Sink.Info("fc.union.max_diff_m", maxU);
                            Sink.Info("fc.union.max_m_gpu", chain.LiftMaxM);
                            Sink.Info("fc.union.max_m_cpu", ground.LiftMaxM);
                            Sink.AtMost("fc.mix.texels_above_bar", overM, 0);
                            Sink.Info("fc.mix.max_diff_rel", maxM);
                            table.Add("mix worst: " + worst);
                            table.Add("union lift (second bake at " + Fs(ut2, "0") + " with the first): above bar " + overU + " of " + totalU + ", max diff "
                                      + Fs(maxU, "0.00") + " m; mix w " + Fs(MixW, "0.00") + ": above bar " + overM + " of " + totalM + ", max diff " + Fs(maxM, "0.0000"));
                        }
                    }
                }
                if (terrTex != null) UnityEngine.Object.Destroy(terrTex);
            }
            Directory.CreateDirectory(Output);
            File.WriteAllText(Path.Combine(Output, "field-chain-parity.txt"), string.Join(Environment.NewLine, table.ToArray()) + Environment.NewLine);
            Sink.Flag("fc.completed", true);
        }

        // [CLAUDE] the lift pass's numbers (the stub's types: Cu top 2 000 m, deck top 1 500 m, half bands 100 m, bases 600 / 800 m, H_b 1 to
        // 3 km) and the parity bar (float division on the GPU vs the CPU, one half ulp: 1 m + 0.002 relative)
        private static readonly FieldTerrainChain.LiftParams LiftP = new FieldTerrainChain.LiftParams
            { Top0 = 2000f, Top1 = 1500f, Hi0 = 2100f, Hi1 = 1600f, Base0 = 600f, Base1 = 800f, HbLo = 1000f, HbHi = 3000f };
        private const double LiftBarM = 1.0, LiftBarRel = 0.002;

        // THE STEP OF LiftType AT shift = 0: a type's unpadded lift is 0 for shift <= 0 and (hi - top) + shift above (hi - top = 100 m here),
        // so a shift within rounding of 0 may land on opposite sides on the GPU and in the twin and differ by ~(hi - top) x LiftPad + LiftPadM.
        // A texel above the bar counts as AT THE STEP only if (1) some type's twin |shift| is within the float32 rounding bound below, and (2)
        // the GPU value equals the twin's value with that type on the other side of the step (its children's max kept) within the same bar.
        // ROUNDING BOUND (both sides read the same half inputs - the GPU's own cover / height and the uploaded terrain - so only float32
        // operations differ; u = 2^-24 the unit roundoff, a correctly rounded op errs <= u |result|, the GPU's division <= 2.5 ulp <= 5u |result|
        // (D3D11 float division tolerance); a max / min of perturbed values errs <= the largest perturbation). One side, per type with Q the
        // largest |height / cover| and D the largest |delta| of its texels:
        //   d = h / c - base:           e_d = 5u Q + u D
        //   x = (hi + dMin) - heMax:    e_x = e_d + u (|hi| + D) + u |x|
        //   r = x / H_b:                e_r = e_x / H_b + 5u |r|
        //   b = saturate(1 - r):        e_b = e_r + u
        //   q = max(0, Delta max) b:    e_q = max(0, Delta max) e_b + u |q|
        //   shift = dMax + q:           e_s = e_d + e_q + u |shift|
        // and the GPU-to-twin bound is 2 e_s (each side within e_s of the exact value).
        private static bool AtLiftStep(int l, int k, int s, float gpu, ushort[] cover, ushort[] height, FieldTerrainChain ground)
        {
            int f = k / (s * s), r0 = k - f * s * s, j = r0 / s, i = r0 - j * s;
            FieldTerrainChain.LiftTrace t = FieldTerrainChain.Trace(cover, height, cover, height, ground.Terrain[l], s, f, i, j, LiftP);
            float children = 0f;
            if (l > 0)
            {
                ushort[] below = ground.Lift[l - 1];
                int sb = 2 * s;
                for (int q = 0; q < 4; q++)
                    children = Math.Max(children, ReDefinition.Atmospheres.FieldQuery.HalfPrecision.FromBits(below[(f * sb + 2 * j + (q >> 1)) * sb + 2 * i + (q & 1)]));
            }
            const double u = 1.0 / 16777216.0;
            bool at = false;
            string why = "";
            for (int ty = 0; ty < 2; ty++)
            {
                bool has = ty == 0 ? t.Has0 : t.Has1;
                if (!has) continue;
                float hi = ty == 0 ? LiftP.Hi0 : LiftP.Hi1, top = ty == 0 ? LiftP.Top0 : LiftP.Top1;
                double dMax = ty == 0 ? t.DMax0 : t.DMax1, dMin = ty == 0 ? t.DMin0 : t.DMin1, qMax = ty == 0 ? t.Q0 : t.Q1;
                double shift = ty == 0 ? t.Shift0 : t.Shift1, hb = ty == 0 ? t.Hb0 : t.Hb1;
                double dAbs = Math.Max(Math.Abs(dMax), Math.Abs(dMin));
                double x = hi + dMin - t.HeMax, rr = x / hb, b = Math.Min(1.0, Math.Max(0.0, 1.0 - rr)), dl = Math.Max(0.0, t.DlMax), qq = dl * b;
                double ed = 5 * u * qMax + u * dAbs;
                double ex = ed + u * (Math.Abs(hi) + dAbs) + u * Math.Abs(x);
                double er = ex / hb + 5 * u * Math.Abs(rr);
                double eb = er + u;
                double eq = dl * eb + u * Math.Abs(qq);
                double es = ed + eq + u * Math.Abs(shift);
                double bound = 2 * es;
                // the twin's value with this type on the other side of the step
                float rawOther = ty == 0 ? t.Raw1 : t.Raw0;
                float flipped = shift > 0.0 ? 0f : (hi - top) + 0f;
                float own = Math.Max(rawOther, flipped);
                float other = own > 0f ? own * FieldTerrainChain.LiftPad + FieldTerrainChain.LiftPadM : 0f;
                other = Math.Max(other, children);
                bool near = Math.Abs(shift) <= bound;
                bool matches = Math.Abs(gpu - other) <= LiftBarM + LiftBarRel * Math.Abs(other);
                why += " type " + ty + ": shift " + shift.ToString("R", CultureInfo.InvariantCulture) + " bound " + bound.ToString("G4", CultureInfo.InvariantCulture)
                       + " other side " + other.ToString("0.###", CultureInfo.InvariantCulture) + (near && matches ? " AT STEP" : "")
                       + " (dMax " + dMax.ToString("R", CultureInfo.InvariantCulture) + ", dMin " + dMin.ToString("R", CultureInfo.InvariantCulture) + ", Q " + qMax.ToString("0.###", CultureInfo.InvariantCulture)
                       + ", heMax " + t.HeMax.ToString("0.###", CultureInfo.InvariantCulture) + ", DlMax " + t.DlMax.ToString("0.###", CultureInfo.InvariantCulture) + ", H_b " + hb + ")";
                if (near && matches) at = true;
            }
            Debug.Log("WEATHERPLAYER fc.lift.texel_above_bar level " + l + " face " + f + " i " + i + " j " + j + ": GPU " + gpu.ToString("0.###", CultureInfo.InvariantCulture)
                      + ", twin own " + Math.Max(t.Raw0, t.Raw1).ToString("0.###", CultureInfo.InvariantCulture) + ", children " + children.ToString("0.###", CultureInfo.InvariantCulture)
                      + ";" + why + (at ? " -> at the step" : " -> NOT at the step"));
            return at;
        }
        // [CLAUDE] D-GF-28 the mix's check: the weight, and the bar relative to max(1, |value|) on every channel: one half step (2^-10;
        // gpf1-check-parity2: the GPU's float -> half store truncates, precip 8.99992 stored 8.9921875, one step below)
        private const float MixW = 0.37f;
        private const double MixBar = 0.001;

        // one level of a Tex2DArray texture read back as half bits (slice-major, then rows, ch channels)
        private static IEnumerator ReadBits(RenderTexture rt, int level, int s, int ch, TextureFormat format, Action<ushort[]> done)
        {
            var o = new ushort[6 * s * s * ch];
            for (int face = 0; face < 6; face++)
            {
                AsyncGPUReadbackRequest r = AsyncGPUReadback.Request(rt, level, 0, s, 0, s, face, 1, format);
                while (!r.done) yield return null;
                if (r.hasError)
                {
                    done(null);
                    yield break;
                }
                NativeArray<ushort> d = r.GetData<ushort>();
                for (int k = 0; k < s * s * ch; k++) o[face * s * s * ch + k] = d[k];
            }
            done(o);
        }

        // one level of a Tex2DArray RGBAHalf texture read back as floats (slice-major, then rows, 4 channels)
        private static IEnumerator ReadLevel(RenderTexture rt, int level, int s, Action<float[]> done)
        {
            var o = new float[6 * s * s * 4];
            for (int face = 0; face < 6; face++)
            {
                AsyncGPUReadbackRequest r = AsyncGPUReadback.Request(rt, level, 0, s, 0, s, face, 1, TextureFormat.RGBAHalf);
                while (!r.done) yield return null;
                if (r.hasError)
                {
                    done(null);
                    yield break;
                }
                NativeArray<ushort> d = r.GetData<ushort>();
                for (int k = 0; k < s * s * 4; k++) o[face * s * s * 4 + k] = Mathf.HalfToFloat(d[k]);
            }
            done(o);
        }

        // 4 096 output texels: 3 072 random, 512 in the gutters, 256 on face edges, the 24 corner neighbourhoods (4 x 4 each, 384), rest random
        private static List<int[]> Points(int size, int n)
        {
            var rng = new System.Random(2049);
            var pts = new List<int[]>();
            int gut = FieldChainBake.Gutter;
            for (int k = 0; k < 3072; k++) pts.Add(new[] { rng.Next(6), rng.Next(size), rng.Next(size) });
            for (int k = 0; k < 512; k++)
            {
                int f = rng.Next(6), along = rng.Next(size), depth = rng.Next(gut), side = rng.Next(4);
                int i = side == 0 ? depth : side == 1 ? size - 1 - depth : along, j = side == 2 ? depth : side == 3 ? size - 1 - depth : along;
                pts.Add(new[] { f, i, j });
            }
            for (int k = 0; k < 256; k++)
            {
                int f = rng.Next(6), along = gut + rng.Next(n), side = rng.Next(4), e = side < 2 ? (side == 0 ? gut : gut + n - 1) : along;
                pts.Add(side < 2 ? new[] { f, e, along } : new[] { f, along, side == 2 ? gut : gut + n - 1 });
            }
            for (int f = 0; f < 6; f++)
                foreach (int ci in new[] { gut - 2, gut + n - 2 })
                    foreach (int cj in new[] { gut - 2, gut + n - 2 })
                        for (int dj = 0; dj < 4; dj++)
                            for (int di = 0; di < 4; di++)
                                pts.Add(new[] { f, ci + di, cj + dj });
            while (pts.Count < 4096) pts.Add(new[] { rng.Next(6), rng.Next(size), rng.Next(size) });
            return pts;
        }
    }
}
