using System;
using System.Collections;
using System.Collections.Generic;
using ReDefinition.Atmospheres;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // BUILD CHECK B4.1 (AKTUELLER-PLAN H; -mode scene -scene unit-fill): the GPU fill of the cumulus units (the shader
    // Hidden/ReDefinition/Atmospheres/UnitFill) against the CPU fill (src/Atmospheres/Units/UnitFill.cs, itself exact against gen5.py) for
    // the SAME domes and the SAME noise: 600 units of 50 to 700 m in a periodic block of 256 x 256 x 90 cells of 40 m (base 520 m, lid
    // 2250 m). Read back and compared cell by cell; then the three passes timed (median of 60 frames) when the proxy's timers are there.
    [WeatherScene("unit-fill")]
    public sealed class UnitFillScene : WeatherSceneBase
    {
        private const int N = 256, NZ = 90, Tile = 8;
        private const double D = 40.0, Base = 520.0, Lid = 2250.0;

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct GpuDome { public Vector4 A, B; public int I0, I1, J0, J1, K0, K1, P0, P1; }

        public override IEnumerator Run()
        {
            Shader shader = Shader.Find("Hidden/ReDefinition/Atmospheres/UnitFill");
            Sink.Flag("unitfill.shader_found", shader != null);
            if (shader == null) yield break;
            var mat = new Material(shader);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            // the domes
            var rng = UnitRandom.For(1, 0xF111);
            var domes = new List<UnitSphere>(); var one = new List<UnitSphere>();
            for (int u = 0; u < 600; u++)
            {
                double r = Math.Min(50.0 * Math.Pow(1.0 - rng.Next(), -1.0 / 1.8), 700.0);
                double cx = rng.Next() * N * D, cy = rng.Next() * N * D;
                one.Clear(); CumulusUnit.Build(ref rng, cx, cy, r, Base, Lid, 0.0, one); domes.AddRange(one);
            }
            SpectralNoise.Pair(N, N, NZ, 1, out float[] coarse, out float[] fine, 1.0);
            Sink.Info("unitfill.domes", domes.Count);
            Sink.Info("unitfill.cpu_noise_ms", watch.ElapsedMilliseconds);
            // the CPU fill
            var g = new UnitGrid(N, N, NZ, D, periodic: true);
            watch.Restart();
            float[] qf = UnitFill.Empty(g), qr = UnitFill.Empty(g), want = new float[g.Count];
            UnitFill.Put(g, domes, qf, qr);
            UnitFill.Extinction(g, qf, qr, coarse, fine, Base, want);
            Sink.Info("unitfill.cpu_fill_ms", watch.ElapsedMilliseconds);
            // the GPU's inputs: domes with their boxes, the tiles' lists, the noise as 3D textures (x fastest)
            var gd = new GpuDome[domes.Count];
            int tiles = N / Tile; var lists = new List<int>[tiles * tiles];
            for (int t = 0; t < lists.Length; t++) lists[t] = new List<int>();
            var seen = new HashSet<int>();
            for (int n = 0; n < domes.Count; n++)
            {
                UnitSphere s = domes[n];
                double ex = 1.6 * s.R * (1.0 + s.Vs * Math.Max(Math.Abs(s.ShX), Math.Abs(s.ShY)));
                int i0 = (int)((s.X - ex) / D), i1 = (int)((s.X + ex) / D) + 1, j0 = (int)((s.Y - ex) / D), j1 = (int)((s.Y + ex) / D) + 1;
                int k0 = Math.Max(0, (int)((s.Z - 1.6 * s.R * s.Vs) / D)), k1 = Math.Min(NZ, (int)((s.Z + 1.6 * s.R * s.Vs) / D) + 1);
                gd[n] = new GpuDome { A = new Vector4((float)s.X, (float)s.Y, (float)s.Z, (float)s.R), B = new Vector4((float)s.Vs, (float)s.ShX, (float)s.ShY, s.Remnant ? 1f : 0f), I0 = i0, I1 = i1, J0 = j0, J1 = j1, K0 = k0, K1 = k1 };
                if (k0 >= k1) continue;
                seen.Clear();
                for (int i = i0; i < i1; i += 1)
                    for (int j = j0; j < j1; j += 1)
                    {
                        int ti = (((i % N) + N) % N) / Tile, tj = (((j % N) + N) % N) / Tile, key = tj * tiles + ti;
                        if (seen.Add(key)) lists[key].Add(n);
                    }
            }
            var start = new uint[lists.Length]; var count = new uint[lists.Length]; var flat = new List<uint>();
            for (int t = 0; t < lists.Length; t++) { start[t] = (uint)flat.Count; count[t] = (uint)lists[t].Count; foreach (int n in lists[t]) flat.Add((uint)n); }
            var bDomes = new ComputeBuffer(gd.Length, 64); bDomes.SetData(gd);
            var bStart = new ComputeBuffer(start.Length, 4); bStart.SetData(start);
            var bCount = new ComputeBuffer(count.Length, 4); bCount.SetData(count);
            var bList = new ComputeBuffer(Math.Max(1, flat.Count), 4); bList.SetData(flat.ToArray());
            Texture3D tCoarse = Volume(coarse), tFine = Volume(fine);
            var rtQ = new RenderTexture(N, N, 0, RenderTextureFormat.RGFloat) { dimension = TextureDimension.Tex3D, volumeDepth = NZ, filterMode = FilterMode.Point };
            var rtTop = new RenderTexture(N, N, 0, RenderTextureFormat.RFloat) { filterMode = FilterMode.Point };
            var rtExt = new RenderTexture(N, N, 0, RenderTextureFormat.RFloat) { dimension = TextureDimension.Tex3D, volumeDepth = NZ, filterMode = FilterMode.Point };
            rtQ.Create(); rtTop.Create(); rtExt.Create();
            mat.SetBuffer("_Domes", bDomes); mat.SetBuffer("_TileStart", bStart); mat.SetBuffer("_TileCount", bCount); mat.SetBuffer("_TileList", bList);
            mat.SetTexture("_Q", rtQ); mat.SetTexture("_Coarse", tCoarse); mat.SetTexture("_Fine", tFine); mat.SetTexture("_Top", rtTop);
            mat.SetVector("_N", new Vector4(N, N, NZ, tiles));
            mat.SetVector("_Grid", new Vector4((float)D, 0f, Tile, 1f));
            mat.SetVector("_Water", new Vector4((float)Base, (float)UnitFill.WaterPerM, (float)UnitFill.WaterExponent, (float)UnitFill.Cap));
            Sink.Info("unitfill.tile_list_entries", flat.Count);
            var cmd = new CommandBuffer { name = "unit-fill" };
            Record(cmd, mat, rtQ, rtTop, rtExt, false);
            Graphics.ExecuteCommandBuffer(cmd);
            // read back and compare
            float[] got = null;
            AsyncGPUReadback.Request(rtExt, 0, 0, N, 0, N, 0, NZ, TextureFormat.RFloat, r =>
            {
                if (r.hasError) return;
                got = new float[N * N * NZ];
                for (int k = 0; k < NZ; k++)
                {
                    NativeArray<float> layer = r.GetData<float>(k);
                    for (int j = 0; j < N; j++) for (int i = 0; i < N; i++) got[(i * N + j) * NZ + k] = layer[j * N + i];
                }
            });
            for (int f = 0; f < 120 && got == null; f++) yield return Frames(1);
            Sink.Flag("unitfill.read_back", got != null);
            if (got != null)
            {
                int cloud = 0, differ = 0; double maxDiff = 0, sw = 0, sg = 0;
                for (int i = 0; i < got.Length; i++)
                {
                    if (want[i] > 0f) cloud++;
                    if ((want[i] > 0f) != (got[i] > 0f)) differ++;
                    maxDiff = Math.Max(maxDiff, Math.Abs(want[i] - got[i])); sw += want[i]; sg += got[i];
                }
                Sink.Info("unitfill.cloudy_cells_cpu", cloud);
                Sink.AtMost("unitfill.differing_cells", differ, cloud / 10000 + 5);
                Sink.AtMost("unitfill.largest_difference_per_m", maxDiff, 1e-4);
                Sink.Reference("unitfill.mean_optical_depth_gpu", sg * D / (N * N), sw * D / (N * N), 1e-4, 1e-6);
            }
            // the time of the three passes
            if (WeatherGpuTimer.Start())
            {
                var timed = new CommandBuffer { name = "unit-fill timed" };
                Cam.AddCommandBuffer(CameraEvent.AfterEverything, timed);
                var ms = new List<double>(); var seg = new float[8];
                for (int f = 0; f < 30 + 600 && ms.Count < 60; f++)
                {
                    timed.Clear();
                    WeatherGpuTimer.Mark(timed, WeatherGpuTimer.SlabStart);
                    Record(timed, mat, rtQ, rtTop, rtExt, true);
                    WeatherGpuTimer.Mark(timed, WeatherGpuTimer.SlabMarched);
                    WeatherGpuTimer.Mark(timed, WeatherGpuTimer.SlabComposited);
                    yield return Frames(1);
                    if (f < 30 || !WeatherGpuTimer.Read(seg, out float total, out int number)) continue;
                    float m = seg[WeatherGpuTimer.SlabMarched - WeatherGpuTimer.SlabStart];
                    if (m >= 0f) ms.Add(m);
                }
                Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, timed);
                ms.Sort();
                Sink.Info("unitfill.gpu_ms_256x256x90", ms.Count > 0 ? ms[ms.Count / 2] : double.NaN);
            }
            else Sink.Info("unitfill.gpu_timer_available", 0);
            bDomes.Release(); bStart.Release(); bCount.Release(); bList.Release();
            rtQ.Release(); rtTop.Release(); rtExt.Release();
        }

        private static void Record(CommandBuffer cmd, Material mat, RenderTexture rtQ, RenderTexture rtTop, RenderTexture rtExt, bool timed)
        {
            for (int k = 0; k < NZ; k++)
            {
                cmd.SetRenderTarget(rtQ, 0, CubemapFace.Unknown, k);
                cmd.SetGlobalFloat("_Slice", k);
                cmd.DrawProcedural(Matrix4x4.identity, mat, 0, MeshTopology.Triangles, 3);
            }
            cmd.SetRenderTarget(rtTop);
            cmd.DrawProcedural(Matrix4x4.identity, mat, 1, MeshTopology.Triangles, 3);
            for (int k = 0; k < NZ; k++)
            {
                cmd.SetRenderTarget(rtExt, 0, CubemapFace.Unknown, k);
                cmd.SetGlobalFloat("_Slice", k);
                cmd.DrawProcedural(Matrix4x4.identity, mat, 2, MeshTopology.Triangles, 3);
            }
        }

        private static Texture3D Volume(float[] cpu)
        {
            var t = new Texture3D(N, N, NZ, TextureFormat.RFloat, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Repeat };
            var data = new float[N * N * NZ];
            for (int i = 0; i < N; i++) for (int j = 0; j < N; j++) for (int k = 0; k < NZ; k++) data[(k * N + j) * N + i] = cpu[(i * N + j) * NZ + k];
            t.SetPixelData(data, 0);
            t.Apply(false, false);
            return t;
        }
    }
}
