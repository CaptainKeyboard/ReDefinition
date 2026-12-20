using System;
using System.Collections;
using System.Globalization;
using System.IO;
using System.Reflection;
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
    // S0 P22 round 2 GPU attempt (CODE-CHECK.md section 6) in ONE player start:
    // 1. p20b-i1-parity (count-form parity incl. the cell rows, i1.cells.key_overflows, regime timing),
    // 2. p21-t2 (warp-tier CPU and parity rows),
    // 3. the R0 key capture of round 1 (archive/p22-round1-probes P22CaptureScene) for the keys of -p22Keys, in chunks of 60 into
    //    Output/batchNN (capture.csv, latlon.f32, <i>-a.i1 = the keyframe AT the key UT; the +600 s slot is not written).
    // Rows "p22.*": inputs, per-chunk completion, pack and cell overflows. -mode scene -scene p22-round2 -terrainDir <folder> -p22Keys a,b,...
    [WeatherScene("p22-round2")]
    public sealed class P22Round2Scene : WeatherSceneBase
    {
        private const int Chunk = 60;
        private const double ChunkLimitS = 1140.0;

        private IEnumerator Child(WeatherSceneBase child)
        {
            const BindingFlags f = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(WeatherSceneBase).GetField("Output", f).SetValue(child, Output);
            typeof(WeatherSceneBase).GetField("Sink", f).SetValue(child, Sink);
            return child.Run();
        }

        public override IEnumerator Run()
        {
            var parity = Child(new P20bI1ParityScene());
            while (parity.MoveNext()) yield return parity.Current;
            var t2 = Child(new P21T2Scene());
            while (t2.MoveNext()) yield return t2.Current;
            var capture = Capture();
            while (capture.MoveNext()) yield return capture.Current;
        }

        private IEnumerator Capture()
        {
            var rdf = Resources.Load<ComputeShader>(RdfGridGpu.ComputeName);
            var reg = Resources.Load<ComputeShader>(RegimeI1Gpu.ComputeName);
            var sheet = ScaleSheet.ForHomeBody(600000, 21549.425, true, true, 101.325, ScaleSheet.ProductVariant);
            var raster = P20SceneCommon.Raster(sheet);
            Sink.Flag("p22.inputs", rdf != null && reg != null && raster != null && BitConverter.IsLittleEndian);
            if (rdf == null || reg == null || raster == null || !BitConverter.IsLittleEndian) yield break;
            var body = new SkeletonBody(sheet, 600000, 0, 9203544.6, 0x5EEDUL, raster, true, P20SceneCommon.HomeWeather(sheet));
            string[] keys = WeatherPass.Argument("-p22Keys").Split(',');
            var words = new uint[(int)(I1Layout.KeyframeBytes() / 4)];
            var bytes = new byte[words.Length * 4];
            var ll = WarpTierGrid.LatLonTable(L0Cube.N);
            var coords = new byte[ll.Length * 4];
            Buffer.BlockCopy(ll, 0, coords, 0, coords.Length);
            int chunks = (keys.Length + Chunk - 1) / Chunk;
            bool complete = true;
            using (var host = new GeneratorI1Host(rdf, reg, body, CoverUnion.DecorrelationLengthM(sheet)))
            {
                double previous = -1;
                for (int c = 0; c < chunks && complete; c++)
                {
                    string dir = Path.Combine(Output, "batch" + c.ToString("00", CultureInfo.InvariantCulture));
                    Directory.CreateDirectory(dir);
                    File.WriteAllBytes(Path.Combine(dir, "latlon.f32"), coords);
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    using (var log = new StreamWriter(Path.Combine(dir, "capture.csv"), false))
                    {
                        log.WriteLine("index,request,left,right,alpha,seconds,frames");
                        for (int i = 0; i < Chunk && c * Chunk + i < keys.Length; i++)
                        {
                            int ut = int.Parse(keys[c * Chunk + i], CultureInfo.InvariantCulture);
                            if (ut < 0 || ut % WeatherLattice.Reference.KeyframeSeconds != 0) throw new ArgumentException("Expected lattice UT");
                            var time = new TimeRecord { WeatherUt = ut + 1.0, RateClass = RateClass.R0, PrefetchClass = RateClass.R0 };
                            if (previous >= 0 && ut != previous + WeatherLattice.Reference.KeyframeSeconds) time.Cut = CutReason.TimeJump;
                            int a = 0, b = 0, frames = 0;
                            double alpha = 0.0;
                            do
                            {
                                if (clock.Elapsed.TotalSeconds > ChunkLimitS || host.PackOverflows > 0 || host.KeyPackOverflows > 0)
                                {
                                    complete = false;
                                    break;
                                }
                                host.Frame(time);
                                time.Cut = CutReason.None;
                                frames++;
                                yield return null;
                            } while (!host.TryBracket(time.WeatherUt, out a, out b, out alpha));
                            if (!complete) break;
                            double left = host.Plan.KeyUt(a), right = host.Plan.KeyUt(b);
                            if (left != ut || right != ut + WeatherLattice.Reference.KeyframeSeconds || Math.Abs(alpha * (right - left) - 1) > 1e-5)
                                throw new InvalidOperationException("Unexpected keyframe bracket");
                            host.I1(a).GetData(words);
                            Buffer.BlockCopy(words, 0, bytes, 0, bytes.Length);
                            File.WriteAllBytes(Path.Combine(dir, i + "-a.i1"), bytes);
                            log.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3},{4:R},{5:R},{6}",
                                i, ut, left, right, alpha, clock.Elapsed.TotalSeconds, frames));
                            log.Flush();
                            previous = ut;
                        }
                    }
                    Sink.Info("p22.chunk" + c.ToString("00", CultureInfo.InvariantCulture) + ".seconds", clock.Elapsed.TotalSeconds);
                }
                Sink.AtMost("p22.overflows", host.PackOverflows + host.KeyPackOverflows, 0);
                Sink.AtMost("p22.cell_overflows", host.KeyCellOverflows, 0);
                Sink.Info("p22.cell_waits", host.KeyCellWaits);
                Sink.Flag("p22.complete", complete);
            }
        }
    }
}
