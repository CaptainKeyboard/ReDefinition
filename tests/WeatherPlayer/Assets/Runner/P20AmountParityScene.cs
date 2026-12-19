using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Atmospheres.WeatherState;
using UnityEngine;

namespace ReDefinition.WeatherPlayer
{
    // the home raster of -terrainDir (the game's PluginData/terrain or the runner's store), derived for the sheet; null without it
    internal static class P20SceneCommon
    {
        // D-MOD-1 G2: the generator's column is the body's A3 column from the game's daily-mean sea-level temperature per latitude. The
        // home body's profile of the G0 census dump (tests/data/census/dumps/full-facts-Kerbin.json, -90..90 every 10 deg; the same numbers
        // as ScaleSheetAndColumnTests.HomeSurfaceK), so the scenes' CPU twins and GPU read the game host's column.
        private static readonly double[] HomeSurfaceK =
        {
            240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
            305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
        };

        internal static BodyWeather HomeWeather(ScaleSheet sheet)
        {
            return BodyWeather.FromSurface(new SurfaceTemperatureProfile(HomeSurfaceK), DynamicsReferenceTable.For(sheet.Reference).TroposphereE);
        }

        internal static TerrainRaster Raster(ScaleSheet sheet)
        {
            string path = TerrainRasterCache.HomeFile(WeatherPass.Argument("-terrainDir"));
            TerrainRasterCache.Entry entry;
            string why;
            if (path == null || !TerrainRasterCache.TryLoad(path, out entry, out why) || entry.Raster == null) return null;
            entry.Raster.Derive(sheet);
            Debug.Log("WEATHERPLAYER p20: raster " + Path.GetFileName(path) + " key " + entry.Key.ToString("X16"));
            return entry.Raster;
        }
    }

    // S0 P20a P19'S RH PARITY WHERE IT MATTERS: PER CLOUD AMOUNT (S0-PLAN P20 ADDED 12-12 "CPU-vs-GPU parity <= 0.01 PER CLOUD AMOUNT (P2
    // T2)"; D-P19-1: a MAXIMUM; D-P19-3). The real GPU RDF (list mode, -p20Texels random grid-L0 texels, default 4 096) and the CPU double
    // twin at the same key UTs (default three, floored to the 600 s lattice), both diagnosed by the SAME double diagnosis (RegimeTexel; the
    // diagnosis' HLSL twin is P20b's), so the rows measure what the GPU's RH differences do to the amounts. Rows per key UT and over all:
    // p20.parity.<genus>.max_abs (<= 0.01), p20.parity.total_cover.max_abs (<= 0.01), p20.parity.precip.max_abs (mm/h, info),
    // p20.parity.rh_max_abs (info, P19's number), p20.parity.all.max_abs (<= 0.01); a table p20-amount-parity.txt with the worst texels.
    // -mode scene -scene p20-amount-parity [-terrainDir <folder>] [-p20Texels n] [-p20Uts a,b,c]. No timing.
    [WeatherScene("p20-amount-parity")]
    public sealed class P20AmountParityScene : WeatherSceneBase
    {
        private const double KerbinRadius = 600000.0, KerbinSiderealDay = 21549.425, KerbinYear = 9203544.6;
        private const ulong Seed = 0x5EEDUL;
        private static readonly string[] Names = { "Ci", "Cc", "Cs", "Ac", "As", "Ns", "Sc", "St", "Cu", "Cb" };

        public override IEnumerator Run()
        {
            ComputeShader cs = Resources.Load<ComputeShader>(RdfKeyframeGpu.ComputeName);
            Sink.Flag("p20.compute_loaded", cs != null);
            if (cs == null) yield break;
            ScaleSheet sheet = ScaleSheet.ForHomeBody(KerbinRadius, KerbinSiderealDay, true, true, 101.325, ScaleSheet.ProductVariant);
            TerrainRaster raster = P20SceneCommon.Raster(sheet);
            Sink.Info("p20.raster_loaded", raster != null ? 1 : 0);
            var body = new SkeletonBody(sheet, KerbinRadius, 0.0, KerbinYear, Seed, raster, true, P20SceneCommon.HomeWeather(sheet));
            var sk = new Skeleton(body);
            double lv = CoverUnion.DecorrelationLengthM(sheet);
            var uts = new List<double>();
            foreach (string s in (WeatherPass.Argument("-p20Uts") ?? "12445600,10232200,12362800").Split(','))
            {
                double u;
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out u))
                    uts.Add(Math.Floor(u / WeatherLattice.Reference.KeyframeSeconds) * WeatherLattice.Reference.KeyframeSeconds);
            }
            string nArg = WeatherPass.Argument("-p20Texels");
            int n;
            if (nArg == null || !int.TryParse(nArg, out n)) n = 4096;
            n = Math.Max(64, n);
            var rng = new System.Random(20);
            var texels = new int[n];
            for (int i = 0; i < n; i++) texels[i] = rng.Next(L0Cube.Count);
            var allMax = new double[12];
            double rhAll = 0.0;
            var table = new List<string>();

            using (var gpu = new RdfKeyframeGpu(cs, body, sk, n))
            {
                foreach (double keyUt in uts)
                {
                    gpu.EnsureSnapshots(keyUt, int.MaxValue);
                    bool ready = gpu.Slots.Ready(keyUt);
                    Sink.Flag("p20.window_ready." + keyUt.ToString(CultureInfo.InvariantCulture), ready);
                    if (!ready) continue;
                    gpu.DispatchList(texels, keyUt, false);
                    yield return null;
                    var rh = new Vector4[n];
                    gpu.ListRh.GetData(rh);
                    RdfSchedule sch = gpu.Schedule;
                    var field = new SkeletonRdfField(sk, sch, keyUt, false);
                    field.Prepare();
                    SkeletonSnapshot snap = sk.At(keyUt);
                    var cpu = new double[n * 3];
                    var recC = new I1Record[n];
                    var recG = new I1Record[n];
                    Parallel.For(0, n, i =>
                    {
                        double la, lo;
                        L0Cube.LatLon(texels[i], out la, out lo);
                        la *= Math.PI / 180.0;
                        lo *= Math.PI / 180.0;
                        for (int m = 0; m < 3; m++) cpu[i * 3 + m] = RdfTrace.Trace(field, sch, body.Sv, body.St, body.RadiusM, la, lo, m).Rh;
                        var scratch = new SkeletonSample();
                        recC[i] = new I1Record();
                        recG[i] = new I1Record();
                        RegimeTexel.Diagnose(sk, snap, la, lo, cpu[i * 3], cpu[i * 3 + 1], cpu[i * 3 + 2], scratch, recC[i], lv);
                        RegimeTexel.Diagnose(sk, snap, la, lo, rh[i].x, rh[i].y, rh[i].z, scratch, recG[i], lv);
                    });
                    string key = keyUt.ToString(CultureInfo.InvariantCulture);
                    double rhMax = 0.0;
                    for (int i = 0; i < n; i++)
                        rhMax = Math.Max(rhMax, Math.Max(Math.Abs(rh[i].x - cpu[i * 3]), Math.Max(Math.Abs(rh[i].y - cpu[i * 3 + 1]), Math.Abs(rh[i].z - cpu[i * 3 + 2]))));
                    rhAll = Math.Max(rhAll, rhMax);
                    Sink.Info("p20.parity.rh_max_abs." + key, rhMax);
                    for (int q = 0; q < 12; q++)
                    {
                        double max = 0.0;
                        int worst = 0, above = 0;
                        for (int i = 0; i < n; i++)
                        {
                            double d = q < 10 ? Math.Abs(recC[i].Amount[q] - recG[i].Amount[q])
                                : (q == 10 ? Math.Abs(recC[i]["total_cover"] - recG[i]["total_cover"]) : Math.Abs(recC[i]["precip_rate"] - recG[i]["precip_rate"]));
                            if (d > 0.01) above++;
                            if (d > max)
                            {
                                max = d;
                                worst = i;
                            }
                        }
                        allMax[q] = Math.Max(allMax[q], max);
                        string name = q < 10 ? Names[q] : (q == 10 ? "total_cover" : "precip");
                        if (q < 11) Sink.AtMost("p20.parity." + name + ".max_abs." + key, max, 0.01);
                        else Sink.Info("p20.parity." + name + ".max_abs." + key, max);
                        double wl, wo;
                        L0Cube.LatLon(texels[worst], out wl, out wo);
                        table.Add("key UT " + key + " " + name + ": max " + max.ToString("0.000000", CultureInfo.InvariantCulture) + " at texel " + texels[worst] + " ("
                                  + wl.ToString("0.00", CultureInfo.InvariantCulture) + " / " + wo.ToString("0.00", CultureInfo.InvariantCulture) + "), RH GPU "
                                  + rh[worst].x.ToString("0.0000", CultureInfo.InvariantCulture) + " / " + rh[worst].y.ToString("0.0000", CultureInfo.InvariantCulture) + " / "
                                  + rh[worst].z.ToString("0.0000", CultureInfo.InvariantCulture) + " CPU " + cpu[worst * 3].ToString("0.0000", CultureInfo.InvariantCulture) + " / "
                                  + cpu[worst * 3 + 1].ToString("0.0000", CultureInfo.InvariantCulture) + " / " + cpu[worst * 3 + 2].ToString("0.0000", CultureInfo.InvariantCulture)
                                  + "; above 0.01: " + above);
                    }
                }
            }
            double all = 0.0;
            for (int q = 0; q < 11; q++)
            {
                string name = q < 10 ? Names[q] : "total_cover";
                Sink.AtMost("p20.parity." + name + ".max_abs", allMax[q], 0.01);
                all = Math.Max(all, allMax[q]);
            }
            Sink.Info("p20.parity.precip.max_abs", allMax[11]);
            Sink.Info("p20.parity.rh_max_abs", rhAll);
            Sink.AtMost("p20.parity.all.max_abs", all, 0.01);
            Directory.CreateDirectory(Output);
            File.AppendAllText(Path.Combine(Output, "p20-amount-parity.txt"), string.Join(Environment.NewLine, table.ToArray()) + Environment.NewLine);
            Sink.Flag("p20.completed", true);
        }
    }
}
