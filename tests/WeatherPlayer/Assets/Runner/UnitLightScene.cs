using System;
using System.Collections;
using System.Collections.Generic;
using ReDefinition.Atmospheres;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // BUILD CHECK B4.2b (AKTUELLER-PLAN H; -mode scene -scene unit-light): the light of the units on the GPU (the shader
    // Hidden/ReDefinition/Atmospheres/UnitLight) against the CPU twin (src/Atmospheres/Units/LightTwin.cs, exact against the offline light):
    // a field of 600 cumulus units (256 x 256 x 90 cells of 40 m, as unit-fill), the sun at 30 degrees; the sun's light per cell made on the
    // CPU and uploaded; the box means, the optical depth up and the later scatterings' source of the four axis views made on the GPU, read
    // back and compared cell by cell and by the views' levels (light_eval's measure). Then the GPU time of a view's source pass.
    [WeatherScene("unit-light")]
    public sealed class UnitLightScene : WeatherSceneBase
    {
        private const int N = 256, NZ = 90;
        private const double D = 40.0, Base = 520.0, Lid = 2250.0, Mu0 = 0.5;

        public override IEnumerator Run()
        {
            Shader shader = Shader.Find("Hidden/ReDefinition/Atmospheres/UnitLight");
            Sink.Flag("unitlight.shader_found", shader != null);
            if (shader == null) yield break;
            var mat = new Material(shader);
            // the field (as unit-fill)
            var rng = UnitRandom.For(1, 0xF111);
            var domes = new List<UnitSphere>(); var one = new List<UnitSphere>();
            for (int u = 0; u < 600; u++)
            {
                double r = Math.Min(50.0 * Math.Pow(1.0 - rng.Next(), -1.0 / 1.8), 700.0);
                double cx = rng.Next() * N * D, cy = rng.Next() * N * D;
                one.Clear(); CumulusUnit.Build(ref rng, cx, cy, r, Base, Lid, 0.0, one); domes.AddRange(one);
            }
            SpectralNoise.Pair(N, N, NZ, 1, out float[] coarse, out float[] fine, 1.0);
            var g = new UnitGrid(N, N, NZ, D, periodic: true);
            float[] qf = UnitFill.Empty(g), qr = UnitFill.Empty(g), ext = new float[g.Count];
            UnitFill.Put(g, domes, qf, qr);
            UnitFill.Extinction(g, qf, qr, coarse, fine, Base, ext);
            var beta = new double[ext.Length]; for (int i = 0; i < ext.Length; i++) beta[i] = ext[i];
            // the CPU twin
            var watch = System.Diagnostics.Stopwatch.StartNew();
            double[][] means = LightTwin.Means(beta, N, N, NZ, D);
            double[] light = LightTwin.Sunlight(beta, N, N, NZ, D, Mu0);
            Sink.Info("unitlight.cpu_means_and_sunlight_ms", watch.ElapsedMilliseconds);
            var want = new double[4][];
            for (int v = 0; v < 4; v++) want[v] = LightTwin.LaterSource(beta, N, N, NZ, D, Mu0, v, means, light);
            // the GPU
            Texture3D tBeta = Volume(beta), tLight = Volume(light);
            var rtA = Rt(); var rtB = Rt(); var rtUp = Rt(); var rtSrc = Rt();
            var rtM = new RenderTexture[6]; for (int b = 1; b < 6; b++) rtM[b] = Rt();
            mat.SetVector("_N", new Vector4(N, N, NZ, 0)); mat.SetFloat("_D", (float)D);
            mat.SetFloat("_Mu0", (float)Mu0); mat.SetFloat("_Ys", LightNetWeights.Ys);
            mat.SetVector("_Sun", new Vector4((float)Math.Sqrt(1 - Mu0 * Mu0), 0f, (float)-Mu0, 0f));
            mat.SetFloatArray("_W0", LightNetWeights.W0); mat.SetFloatArray("_B0", LightNetWeights.B0); mat.SetFloatArray("_W1", LightNetWeights.W1);
            mat.SetFloatArray("_B1", LightNetWeights.B1); mat.SetFloatArray("_W2", LightNetWeights.W2); mat.SetFloat("_B2", LightNetWeights.B2[0]);
            mat.SetFloatArray("_Mx", LightNetWeights.Mx); mat.SetFloatArray("_Sx", LightNetWeights.Sx);
            mat.SetTexture("_Beta", tBeta); mat.SetTexture("_Light", tLight); mat.SetTexture("_Up", rtUp); mat.SetTexture("_M0", tBeta);
            for (int b = 1; b < 6; b++) mat.SetTexture("_M" + b, rtM[b]);
            var cmd = new CommandBuffer { name = "unit-light" };
            for (int b = 1; b < 6; b++)
            {
                int size = (int)Math.Round(LightTwin.Box[b] / D);
                Slices(cmd, mat, 0, rtA, tBeta, 0, size);
                Slices(cmd, mat, 0, rtB, rtA, 1, size);
                Slices(cmd, mat, 0, rtM[b], rtB, 2, size);
            }
            Slices(cmd, mat, 1, rtUp, null, 0, 1);
            Graphics.ExecuteCommandBuffer(cmd);
            double worstCell = 0, worstLevel = 0;
            for (int v = 0; v < 4; v++)
            {
                double[] dv = LightTwin.Views[v];
                mat.SetVector("_View", new Vector4((float)dv[0], (float)dv[1], (float)dv[2], 0f)); mat.SetFloat("_ViewIndex", v);
                cmd.Clear(); Slices(cmd, mat, 2, rtSrc, null, 0, 1); Graphics.ExecuteCommandBuffer(cmd);
                double[] got = null;
                yield return ReadBack(rtSrc, r => got = r);
                if (got == null) { Sink.Flag("unitlight.read_back_view" + v, false); continue; }
                double big = 0, diff = 0; for (int c = 0; c < got.Length; c++) { big = Math.Max(big, Math.Abs(want[v][c])); diff = Math.Max(diff, Math.Abs(got[c] - want[v][c])); }
                double[] tv = LightTwin.ToViewer(beta, N, N, NZ, D, v);
                double lw = LightTwin.Level(want[v], beta, tv, D), lg = LightTwin.Level(got, beta, tv, D);
                worstCell = Math.Max(worstCell, diff / Math.Max(big, 1e-30)); worstLevel = Math.Max(worstLevel, Math.Abs(lg / lw - 1));
                Sink.Info("unitlight.view" + v + ".level_cpu", lw); Sink.Info("unitlight.view" + v + ".level_gpu", lg);
            }
            Sink.AtMost("unitlight.source_largest_difference_of_largest", worstCell, 1e-3);
            Sink.AtMost("unitlight.level_relative_difference", worstLevel, 1e-4);
            // B4.2c: the perspective march, the CPU twin against the GPU on a small picture, then pictures to look at and the cost
            double L = N * D;
            double[] cam = { -1500.0, 0.5 * L, 2600.0 }, aim = { 0.5 * L, 0.5 * L, 900.0 };
            double[] fwd = Norm(new[] { aim[0] - cam[0], aim[1] - cam[1], aim[2] - cam[2] });
            double[] right = Norm(new[] { fwd[1], -fwd[0], 0.0 }), up = { right[1] * fwd[2] - right[2] * fwd[1], right[2] * fwd[0] - right[0] * fwd[2], right[0] * fwd[1] - right[1] * fwd[0] };
            double tanHalf = Math.Tan(30.0 * Math.PI / 180.0);
            var march = new UnitMarch(beta, N, N, NZ, D, Mu0, light, means);
            const int PW = 160, PH = 90;
            watch.Restart();
            float[] twin = march.Picture(PW, PH, cam, fwd, right, up, tanHalf);
            Sink.Info("unitmarch.cpu_ms_160x90", watch.ElapsedMilliseconds);
            mat.SetVector("_Cam", V(cam)); mat.SetVector("_Fwd", V(fwd)); mat.SetVector("_Right", V(right)); mat.SetVector("_UpV", V(up));
            mat.SetFloat("_TanHalf", (float)tanHalf); mat.SetFloat("_MaxSteps", march.MaxSteps); mat.SetFloat("_K", (float)march.Kfactor());
            var small = new RenderTexture(PW, PH, 0, RenderTextureFormat.RFloat) { filterMode = FilterMode.Point }; small.Create();
            mat.SetVector("_Img", new Vector4(PW, PH, 0, 0));
            cmd.Clear(); cmd.SetRenderTarget(small); cmd.DrawProcedural(Matrix4x4.identity, mat, 3, MeshTopology.Triangles, 3); Graphics.ExecuteCommandBuffer(cmd);
            float[] gpu = null;
            AsyncGPUReadback.Request(small, 0, TextureFormat.RFloat, r => { if (!r.hasError) gpu = r.GetData<float>().ToArray(); });
            for (int f = 0; f < 120 && gpu == null; f++) yield return Frames(1);
            if (gpu != null)
            {
                double big = 0, diff = 0, sc = 0, sg = 0;
                for (int p = 0; p < gpu.Length; p++) { big = Math.Max(big, twin[p]); diff = Math.Max(diff, Math.Abs(gpu[p] - twin[p])); sc += twin[p]; sg += gpu[p]; }
                Sink.Info("unitmarch.picture_level_cpu", sc / gpu.Length);
                Sink.AtMost("unitmarch.pixel_largest_difference_of_brightest", diff / Math.Max(big, 1e-30), 1e-3);
                Sink.AtMost("unitmarch.level_relative_difference", Math.Abs(sg / sc - 1), 1e-4);
                SavePicture(twin, PW, PH, big, "unitmarch_cpu_160x90.png");
                SavePicture(gpu, PW, PH, big, "unitmarch_gpu_160x90.png");
            }
            else Sink.Flag("unitmarch.read_back", false);
            // the cost of the march at the production march's half picture and DLSS Quality's internal picture at 2560 x 1440
            foreach (Vector2Int size in new[] { new Vector2Int(853, 480), new Vector2Int(1707, 960) })
            {
                var rt = new RenderTexture(size.x, size.y, 0, RenderTextureFormat.RFloat) { filterMode = FilterMode.Point }; rt.Create();
                mat.SetVector("_Img", new Vector4(size.x, size.y, 0, 0));
                if (WeatherGpuTimer.Start())
                {
                    var timedM = new CommandBuffer { name = "unit-march timed" };
                    Cam.AddCommandBuffer(CameraEvent.AfterEverything, timedM);
                    var msM = new List<double>(); var segM = new float[8];
                    for (int f = 0; f < 630 && msM.Count < 60; f++)
                    {
                        timedM.Clear();
                        WeatherGpuTimer.Mark(timedM, WeatherGpuTimer.SlabStart);
                        timedM.SetRenderTarget(rt); timedM.DrawProcedural(Matrix4x4.identity, mat, 3, MeshTopology.Triangles, 3);
                        WeatherGpuTimer.Mark(timedM, WeatherGpuTimer.SlabMarched);
                        WeatherGpuTimer.Mark(timedM, WeatherGpuTimer.SlabComposited);
                        yield return Frames(1);
                        if (f < 30 || !WeatherGpuTimer.Read(segM, out float totalM, out int numberM)) continue;
                        float m = segM[WeatherGpuTimer.SlabMarched - WeatherGpuTimer.SlabStart];
                        if (m >= 0f) msM.Add(m);
                    }
                    Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, timedM);
                    msM.Sort();
                    Sink.Info("unitmarch.gpu_ms_" + size.x + "x" + size.y, msM.Count > 0 ? msM[msM.Count / 2] : double.NaN);
                }
                if (size.x == 853)
                {
                    float[] pic = null;
                    AsyncGPUReadback.Request(rt, 0, TextureFormat.RFloat, r => { if (!r.hasError) pic = r.GetData<float>().ToArray(); });
                    for (int f = 0; f < 120 && pic == null; f++) yield return Frames(1);
                    if (pic != null) { double mx = 0; foreach (float v in pic) mx = Math.Max(mx, v); SavePicture(pic, size.x, size.y, mx, "unitmarch_gpu_853x480.png"); }
                }
                rt.Release();
            }
            // the GPU time of one view's source pass (the nadir), median of 60 frames
            if (WeatherGpuTimer.Start())
            {
                mat.SetVector("_View", new Vector4(0, 0, 1, 0)); mat.SetFloat("_ViewIndex", 0);
                var timed = new CommandBuffer { name = "unit-light timed" };
                Cam.AddCommandBuffer(CameraEvent.AfterEverything, timed);
                var ms = new List<double>(); var seg = new float[8];
                for (int f = 0; f < 630 && ms.Count < 60; f++)
                {
                    timed.Clear();
                    WeatherGpuTimer.Mark(timed, WeatherGpuTimer.SlabStart);
                    Slices(timed, mat, 2, rtSrc, null, 0, 1);
                    WeatherGpuTimer.Mark(timed, WeatherGpuTimer.SlabMarched);
                    WeatherGpuTimer.Mark(timed, WeatherGpuTimer.SlabComposited);
                    yield return Frames(1);
                    if (f < 30 || !WeatherGpuTimer.Read(seg, out float total, out int number)) continue;
                    float m = seg[WeatherGpuTimer.SlabMarched - WeatherGpuTimer.SlabStart];
                    if (m >= 0f) ms.Add(m);
                }
                Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, timed);
                ms.Sort();
                Sink.Info("unitlight.gpu_source_ms_256x256x90", ms.Count > 0 ? ms[ms.Count / 2] : double.NaN);
            }
        }

        private static double[] Norm(double[] v) { double l = Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]); return new[] { v[0] / l, v[1] / l, v[2] / l }; }

        private static Vector4 V(double[] v) => new Vector4((float)v[0], (float)v[1], (float)v[2], 0f);

        // A grey picture (the brightest value white, a square-root tone curve so the thin parts show), row 0 at the top, into the output folder.
        private void SavePicture(float[] img, int w, int h, double brightest, string name)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGB24, false);
            var px = new Color32[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    byte g = (byte)(255.0 * Math.Sqrt(Math.Max(0.0, Math.Min(1.0, img[y * w + x] / Math.Max(brightest, 1e-30)))));
                    px[(h - 1 - y) * w + x] = new Color32(g, g, g, 255);
                }
            tex.SetPixels32(px); tex.Apply();
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(Output, name), tex.EncodeToPNG());
        }

        private static RenderTexture Rt()
        {
            var rt = new RenderTexture(N, N, 0, RenderTextureFormat.RFloat) { dimension = TextureDimension.Tex3D, volumeDepth = NZ, filterMode = FilterMode.Point };
            rt.Create(); return rt;
        }

        private static void Slices(CommandBuffer cmd, Material mat, int pass, RenderTexture target, Texture input, int axis, int size)
        {
            if (input != null) cmd.SetGlobalTexture("_In", input);
            cmd.SetGlobalFloat("_Axis", axis); cmd.SetGlobalFloat("_Size", size);
            for (int k = 0; k < NZ; k++)
            {
                cmd.SetRenderTarget(target, 0, CubemapFace.Unknown, k);
                cmd.SetGlobalFloat("_Slice", k);
                cmd.DrawProcedural(Matrix4x4.identity, mat, pass, MeshTopology.Triangles, 3);
            }
        }

        private IEnumerator ReadBack(RenderTexture rt, Action<double[]> done)
        {
            double[] got = null;
            AsyncGPUReadback.Request(rt, 0, 0, N, 0, N, 0, NZ, TextureFormat.RFloat, r =>
            {
                if (r.hasError) return;
                got = new double[N * N * NZ];
                for (int k = 0; k < NZ; k++)
                {
                    NativeArray<float> layer = r.GetData<float>(k);
                    for (int j = 0; j < N; j++) for (int i = 0; i < N; i++) got[(i * N + j) * NZ + k] = layer[j * N + i];
                }
            });
            for (int f = 0; f < 120 && got == null; f++) yield return Frames(1);
            done(got);
        }

        private static Texture3D Volume(double[] cpu)
        {
            var t = new Texture3D(N, N, NZ, TextureFormat.RFloat, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Repeat };
            var data = new float[N * N * NZ];
            for (int i = 0; i < N; i++) for (int j = 0; j < N; j++) for (int k = 0; k < NZ; k++) data[(k * N + j) * N + i] = (float)cpu[(i * N + j) * NZ + k];
            t.SetPixelData(data, 0);
            t.Apply(false, false);
            return t;
        }
    }
}
