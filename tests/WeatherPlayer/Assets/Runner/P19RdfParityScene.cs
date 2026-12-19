using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using ReDefinition.Atmospheres.Advection;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using UnityEngine;

namespace ReDefinition.WeatherPlayer
{
    // S0 P19 THE GPU PARITY OF THE RDF MOISTURE (S0-PLAN P19 Done "parity CPU vs GPU <= 0.01"; P2-v4 T2 "parity CPU twin vs GPU"). Kerbin's
    // skeleton (P18, seed 0x5EED, s_v 3.5 product sheet) with the home raster from -terrainDir (the game's PluginData/terrain or the
    // runner's store; without it: ocean everywhere, no h_eff). The compute ReDefinitionAtmospheresRdf.compute comes from Assets/Linked/Resources
    // (P19.txt). Steps:
    //   1. list mode: -p19Texels random grid-L0 texels (default 4 096, seed 19) at the keyframe -p19Ut (default 12 445 600 s, on the 600 s
    //      lattice), all three levels, with the debug origins; the CPU twin (RdfTrace over SkeletonRdfField, double) on the same texels;
    //      rows p19.parity.level<m>.{rh_max_abs (<= 0.01), rh_p99, rh_mean, above_bar, origin_max_m}, p19.parity.all.rh_max_abs;
    //   2. keyframe mode: RdfKeyframePlan at WeatherUt = UT + 1 s in R0 builds the bracket in slices (one slice per frame); rows
    //      p19.keyframe.{frames, bracket_ready, matches_list (the full keyframe at the list texels against step 1, <= 1e-6), finite,
    //      mean_rh_level<m>}; a table p19-parity.txt with the worst arrivals.
    // -mode scene -scene p19-rdf-parity [-terrainDir <folder>] [-p19Texels n] [-p19Ut s]. No proxy, no upscaler, no timing (P19 has no GPU
    // timing; T2 is P21's).
    [WeatherScene("p19-rdf-parity")]
    public sealed class P19RdfParityScene : WeatherSceneBase
    {
        private const double KerbinRadius = 600000.0, KerbinSiderealDay = 21549.425, KerbinYear = 9203544.6;
        private const ulong Seed = 0x5EEDUL;

        private static double Arg(string name, double fallback)
        {
            string v = WeatherPass.Argument(name);
            double d;
            return v != null && double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out d) ? d : fallback;
        }

        public override IEnumerator Run()
        {
            ComputeShader cs = Resources.Load<ComputeShader>(RdfKeyframeGpu.ComputeName);
            Sink.Flag("p19.compute_loaded", cs != null);
            if (cs == null) yield break;
            ScaleSheet sheet = ScaleSheet.ForHomeBody(KerbinRadius, KerbinSiderealDay, true, true, 101.325, ScaleSheet.ProductVariant);
            TerrainRaster raster = null;
            string dir = WeatherPass.Argument("-terrainDir");
            string path = TerrainRasterCache.HomeFile(dir);
            TerrainRasterCache.Entry entry;
            string why;
            if (path != null && TerrainRasterCache.TryLoad(path, out entry, out why) && entry.Raster != null)
            {
                entry.Raster.Derive(sheet);
                raster = entry.Raster;
                // the raster's identity, so the CPU half can be matched to the test body's raster (P19-CHECK 5)
                Debug.Log("WEATHERPLAYER p19: raster " + Path.GetFileName(path) + " key " + entry.Key.ToString("X16"));
                Sink.Info("p19.raster_key_low32", (double)(entry.Key & 0xFFFFFFFFUL));
            }
            Sink.Info("p19.raster_loaded", raster != null ? 1 : 0);
            var body = new SkeletonBody(sheet, KerbinRadius, 0.0, KerbinYear, Seed, raster, true, P20SceneCommon.HomeWeather(sheet));
            var sk = new Skeleton(body);
            // three key UTs by default (P19-CHECK 5), or -p19Uts a,b,c
            var uts = new List<double>();
            string utArg = WeatherPass.Argument("-p19Uts");
            foreach (string s in (utArg ?? "12445600,10232200,12362800").Split(','))
            {
                double u;
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out u))
                    uts.Add(Math.Floor(u / WeatherLattice.Reference.KeyframeSeconds) * WeatherLattice.Reference.KeyframeSeconds);
            }
            int n = Math.Max(64, (int)Arg("-p19Texels", 4096));
            var rng = new System.Random(19);
            var texels = new int[n];
            for (int i = 0; i < n; i++) texels[i] = rng.Next(L0Cube.Count);

            using (var gpu = new RdfKeyframeGpu(cs, body, sk, n))
            {
                // ---- 0. one small timed dispatch first (64 texels; wall clock with a readback, informative: the TDR risk, P19-CHECK F8)
                double keyUt = uts[0];
                gpu.EnsureSnapshots(keyUt, int.MaxValue);
                Sink.Flag("p19.no_slot_overflow", !gpu.Overflow);
                if (gpu.Overflow) yield break;
                var small = new int[64];
                Array.Copy(texels, small, 64);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                gpu.DispatchList(small, keyUt, false);
                var probe = new Vector4[64];
                gpu.ListRh.GetData(probe, 0, 0, 64);
                Sink.Info("p19.small_dispatch_wall_ms", watch.Elapsed.TotalMilliseconds);
                yield return null;

                double allMax = 0.0;
                foreach (double ut in uts)
                {
                    IEnumerator one = ListParity(gpu, body, sk, ut, texels, n);
                    while (one.MoveNext()) yield return one.Current;
                    allMax = Math.Max(allMax, lastMax);
                }
                Sink.AtMost("p19.parity.all.rh_max_abs", allMax, 0.01);
                keyUt = uts[0];
                gpu.EnsureSnapshots(keyUt, int.MaxValue);
                var rh = new Vector4[n];
                gpu.DispatchList(texels, keyUt, false);
                yield return null;
                gpu.ListRh.GetData(rh);
                IEnumerator kf = KeyframeCheck(gpu, keyUt, texels, rh, n);
                while (kf.MoveNext()) yield return kf.Current;
            }
            Sink.Flag("p19.completed", true);
        }

        private double lastMax;

        // ---- 1. list mode against the CPU twin at one key UT
        private IEnumerator ListParity(RdfKeyframeGpu gpu, SkeletonBody body, Skeleton sk, double keyUt, int[] texels, int n)
        {
            {
                gpu.EnsureSnapshots(keyUt, int.MaxValue);
                Sink.Flag("p19.no_slot_overflow." + keyUt.ToString(CultureInfo.InvariantCulture), !gpu.Overflow);
                var watch = System.Diagnostics.Stopwatch.StartNew();
                gpu.DispatchList(texels, keyUt, true);
                yield return null;
                var rh = new Vector4[n];
                var dbg = new Vector4[n * 3];
                gpu.ListRh.GetData(rh);
                gpu.ListDebug.GetData(dbg);
                RdfSchedule sch = gpu.Schedule;
                var field = new SkeletonRdfField(sk, sch, keyUt, false);
                field.Prepare();
                var cpu = new RdfResult[n * 3];
                watch = System.Diagnostics.Stopwatch.StartNew();
                Parallel.For(0, n, i =>
                {
                    double la, lo;
                    L0Cube.LatLon(texels[i], out la, out lo);
                    for (int m = 0; m < 3; m++)
                        cpu[i * 3 + m] = RdfTrace.Trace(field, sch, body.Sv, body.St, body.RadiusM, la * Math.PI / 180.0, lo * Math.PI / 180.0, m);
                });
                Sink.Info("p19.cpu_twin_s", watch.Elapsed.TotalSeconds);
                var table = new List<string> { "# p19-parity: GPU (float) vs CPU twin (double), key UT " + keyUt.ToString(CultureInfo.InvariantCulture) + ", " + n + " texels" };
                double allMax = 0.0;
                bool finite = true;
                for (int m = 0; m < 3; m++)
                {
                    var d = new double[n];
                    double maxO = 0.0, sum = 0.0;
                    int above = 0, worst = 0;
                    for (int i = 0; i < n; i++)
                    {
                        float g = m == 0 ? rh[i].x : (m == 1 ? rh[i].y : rh[i].z);
                        if (float.IsNaN(g) || float.IsInfinity(g)) finite = false;
                        d[i] = Math.Abs(g - cpu[i * 3 + m].Rh);
                        if (d[i] > d[worst]) worst = i;
                        sum += d[i];
                        if (d[i] > 0.01) above++;
                        Vector4 o = dbg[i * 3 + m];
                        Vec3d go = RdfTrace.FromLatLonRad(o.x, o.y);
                        maxO = Math.Max(maxO, Sphere.Distance(go, cpu[i * 3 + m].Origin, body.RadiusM));
                    }
                    double[] sorted = (double[])d.Clone();
                    Array.Sort(sorted);
                    string p = "p19.parity.level" + m + ".";
                    Sink.AtMost(p + "rh_max_abs", sorted[n - 1], 0.01);
                    Sink.Info(p + "rh_p99", sorted[(int)(0.99 * (n - 1))]);
                    Sink.Info(p + "rh_mean", sum / n);
                    Sink.Info(p + "above_bar", above);
                    Sink.Info(p + "origin_max_m", maxO);
                    allMax = Math.Max(allMax, sorted[n - 1]);
                    double wl, wo;
                    L0Cube.LatLon(texels[worst], out wl, out wo);
                    table.Add("level " + m + ": max " + sorted[n - 1].ToString("0.000000", CultureInfo.InvariantCulture) + " at texel " + texels[worst] + " ("
                              + wl.ToString("0.00", CultureInfo.InvariantCulture) + " / " + wo.ToString("0.00", CultureInfo.InvariantCulture) + "): GPU "
                              + (m == 0 ? rh[worst].x : (m == 1 ? rh[worst].y : rh[worst].z)).ToString("0.0000", CultureInfo.InvariantCulture) + ", CPU "
                              + cpu[worst * 3 + m].Rh.ToString("0.0000", CultureInfo.InvariantCulture) + "; p99 "
                              + sorted[(int)(0.99 * (n - 1))].ToString("0.000000", CultureInfo.InvariantCulture) + "; above 0.01: " + above);
                }
                lastMax = allMax;
                Sink.Flag("p19.parity.finite." + keyUt.ToString(CultureInfo.InvariantCulture), finite);
                Directory.CreateDirectory(Output);
                File.AppendAllText(Path.Combine(Output, "p19-parity.txt"), string.Join(Environment.NewLine, table.ToArray()) + Environment.NewLine);
                foreach (string line in table) Debug.Log("WEATHERPLAYER p19: " + line);
            }
        }

        // ---- 2. the keyframe plan builds the bracket in slices, one per frame; the full keyframe at the list texels against list mode
        private IEnumerator KeyframeCheck(RdfKeyframeGpu gpu, double keyUt, int[] texels, Vector4[] rh, int n)
        {
            {
                var plan = new RdfKeyframePlan(WeatherLattice.Reference);
                var rec = new TimeRecord { WeatherUt = keyUt + 1.0, RateClass = RateClass.R0, PrefetchClass = RateClass.R0 };
                int frames = 0, bA = -1, bB = -1;
                double alpha;
                bool ready = false;
                while (frames < 4 * plan.Slices)
                {
                    if (plan.TryBracket(rec.WeatherUt, out bA, out bB, out alpha))
                    {
                        ready = true;
                        break;
                    }
                    RdfSliceWork w = plan.Update(rec);
                    if (w.Any)
                    {
                        gpu.EnsureSnapshots(w.KeyUt, int.MaxValue);
                        if (gpu.Dispatch(w)) plan.Completed(w);
                    }
                    frames++;
                    yield return null;
                }
                Sink.Flag("p19.keyframe.bracket_ready", ready);
                Sink.AtMost("p19.keyframe.frames", frames, 2 * plan.Slices);
                if (ready)
                {
                    var full = new Vector4[L0Cube.Count];
                    gpu.KeyframeRh(bA).GetData(full);
                    double diff = 0.0;
                    int differ = 0;
                    var lines = new List<string> { "# p19 keyframe vs list: i texel lat_deg lon_deg | keyframe rh0 rh1 rh2 | list rh0 rh1 rh2" };
                    float[] arr = RdfKeyframeGpu.ArrivalTable();
                    for (int i = 0; i < n; i++)
                    {
                        Vector4 a = full[texels[i]], b = rh[i];
                        double d = Math.Max(Math.Abs(a.x - b.x), Math.Max(Math.Abs(a.y - b.y), Math.Abs(a.z - b.z)));
                        diff = Math.Max(diff, d);
                        if (d > 1e-6)
                        {
                            differ++;
                            lines.Add(i + " " + texels[i] + " " + (arr[2 * texels[i]] * 180.0 / Math.PI).ToString("0.0000", CultureInfo.InvariantCulture) + " "
                                      + (arr[2 * texels[i] + 1] * 180.0 / Math.PI).ToString("0.0000", CultureInfo.InvariantCulture) + " | "
                                      + a.x.ToString("R", CultureInfo.InvariantCulture) + " " + a.y.ToString("R", CultureInfo.InvariantCulture) + " "
                                      + a.z.ToString("R", CultureInfo.InvariantCulture) + " | " + b.x.ToString("R", CultureInfo.InvariantCulture) + " "
                                      + b.y.ToString("R", CultureInfo.InvariantCulture) + " " + b.z.ToString("R", CultureInfo.InvariantCulture));
                        }
                    }
                    Sink.Info("p19.keyframe.texels_differing", differ);
                    // the differing texels for the diagnosis (D-MOD-2 fix 2)
                    string outDir = WeatherPass.Argument("-out");
                    if (outDir != null) File.WriteAllLines(Path.Combine(outDir, "p19-keyframe-vs-list.txt"), lines.ToArray());
                    Sink.AtMost("p19.keyframe.matches_list", diff, 1e-6);
                    var mean = new double[3];
                    bool ok = true;
                    for (int t = 0; t < full.Length; t++)
                    {
                        Vector4 v = full[t];
                        for (int m = 0; m < 3; m++)
                        {
                            float x = m == 0 ? v.x : (m == 1 ? v.y : v.z);
                            if (float.IsNaN(x) || x < -1e-6f || x > 1.000001f) ok = false;
                            mean[m] += x / full.Length;
                        }
                    }
                    Sink.Flag("p19.keyframe.finite", ok);
                    for (int m = 0; m < 3; m++) Sink.Info("p19.keyframe.mean_rh_level" + m, mean[m]);
                }
            }
        }
    }
}
