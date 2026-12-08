using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // The cost of a small network per march sample (AKTUELLER-PLAN A7 / A10 step 1, PRUEFPROTOKOLL 611; -mode scene -scene light-net-cost,
    // a timing run: the lock is exclusive and the proxy gives the GPU timestamps). A measuring pass only (the shader
    // Hidden/ReDefinition/LightNetCost of the player's own Resources): per pixel a ray of N samples, per sample the 11 mip reads and six
    // exponentials the light candidate needs, without and with a network 20 -> 16 -> 16 -> 1. Targets: the production march's half
    // resolution (853 x 480) and the full internal picture of DLSS Quality at 2560 x 1440 (1707 x 960). Output: lightnet.<w>x<h>.s<N>.
    // reads_ms and .net_ms (medians of 60 frames) as info lines. Nothing here is the product's code.
    [WeatherScene("light-net-cost")]
    public sealed class LightNetCostScene : WeatherSceneBase
    {
        private const int Warm = 30, Samples = 60;

        public override IEnumerator Run()
        {
            Shader shader = Shader.Find("Hidden/ReDefinition/LightNetCost");
            bool ready = shader != null && WeatherGpuTimer.Start();
            Sink.Flag("cost_timers_available", ready);
            if (!ready) yield break;
            var mat = new Material(shader);
            const int n = 128;
            var vol = new Texture3D(n, n, n, TextureFormat.R8, true) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear };
            var data = new byte[n * n * n];
            var rng = new System.Random(7);
            for (int i = 0; i < data.Length; i++)
            {
                int x = i % n, y = i / n % n, z = i / (n * n);
                double v = 0.5 + 0.5 * System.Math.Sin(x * 0.21) * System.Math.Sin(y * 0.17 + z * 0.05) + 0.4 * (rng.NextDouble() - 0.5);
                data[i] = (byte)(v > 0.62 ? 255.0 * System.Math.Min(1.0, (v - 0.62) * 4.0) : 0.0);
            }
            vol.SetPixelData(data, 0);
            vol.Apply(true, false);
            mat.SetTexture("_Vol", vol);
            mat.SetVector("_SunDir", new Vector4(0.6f, 0.3f, 0.74f, 0.5f));
            mat.SetFloatArray("_W0", Weights(rng, 320, 0.3f));
            mat.SetFloatArray("_B0", Weights(rng, 16, 0.1f));
            mat.SetFloatArray("_W1", Weights(rng, 256, 0.3f));
            mat.SetFloatArray("_B1", Weights(rng, 16, 0.1f));
            mat.SetFloatArray("_W2", Weights(rng, 16, 0.3f));
            var cmd = new CommandBuffer { name = "light-net-cost" };
            Cam.AddCommandBuffer(CameraEvent.AfterEverything, cmd);
            var segments = new float[8];
            var sizes = new[] { new Vector2Int(853, 480), new Vector2Int(1707, 960) };
            foreach (Vector2Int size in sizes)
            {
                var rt = new RenderTexture(size.x, size.y, 0, RenderTextureFormat.ARGBHalf) { name = "light net cost target" };
                rt.Create();
                foreach (int count in new[] { 0, 6, 12, 24, 48 })
                {
                    for (int mode = 0; mode < 2; mode++)
                    {
                        if (count == 0 && mode == 1) continue;
                        mat.SetFloat("_Samples", count);
                        mat.SetFloat("_Mode", mode);
                        var ms = new List<double>();
                        for (int i = 0; i < Warm + 1200 && ms.Count < Samples; i++)
                        {
                            cmd.Clear();
                            WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabStart);
                            cmd.Blit(null, rt, mat);
                            WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabMarched);
                            WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabComposited);
                            yield return Frames(1);
                            float total;
                            int number;
                            if (i < Warm || !WeatherGpuTimer.Read(segments, out total, out number)) continue;
                            float m = segments[WeatherGpuTimer.SlabMarched - WeatherGpuTimer.SlabStart];
                            if (m >= 0f) ms.Add(m);
                        }
                        ms.Sort();
                        Sink.Info("lightnet." + size.x + "x" + size.y + ".s" + count + (mode == 0 ? ".reads_ms" : ".net_ms"), ms.Count > 0 ? ms[ms.Count / 2] : double.NaN);
                        if (ms.Count < Samples) Sink.Info("lightnet.short." + size.x + ".s" + count + ".m" + mode, ms.Count);
                    }
                }
                rt.Release();
            }
            Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, cmd);
            Sink.Flag("cost_run_completed", true);
        }

        private static float[] Weights(System.Random rng, int count, float scale)
        {
            var w = new float[count];
            for (int i = 0; i < count; i++) w[i] = (float)(rng.NextDouble() * 2.0 - 1.0) * scale;
            return w;
        }
    }
}
