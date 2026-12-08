using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using ReDefinition.Atmospheres;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // BUILD CHECK B4.3b (AKTUELLER-PLAN H; -mode scene -scene nested-march): the march through two nested volumes on the GPU (pass 5 of
    // Hidden/ReDefinition/Atmospheres/UnitLight) against its CPU twin (NestedMarch). 41 km of cumulus as 4 x 4 tiles of 10.24 km at 40 m
    // (600 units of 50 to 700 m a tile, one noise block for all); the coarse volume = the tiles averaged to 160 m exactly (mean, fraction,
    // clumping); the fine volume = the tile under the camera at 40 m. The camera 2.6 km over that tile's middle, looking along +x 8 degrees
    // down, so the picture holds both volumes and the seam. CPU against GPU on 160 x 90; the GPU picture at 853 x 480 saved and timed.
    [WeatherScene("nested-march")]
    public sealed class NestedMarchScene : WeatherSceneBase
    {
        private const int T = 4, N = 256, NZ = 88, S = 4;
        private const double D = 40.0, Base = 520.0, Lid = 2250.0, Mu0 = 0.5;

        public override IEnumerator Run()
        {
            Shader shader = Shader.Find("Hidden/ReDefinition/Atmospheres/UnitLight");
            string netDir = Path.GetFullPath(Path.Combine(Application.dataPath, "../../../.local/work/von-null/coarse"));
            bool ok = shader != null && File.Exists(Path.Combine(netDir, "coarse_mid.bin"));
            Sink.Flag("nested.shader_and_networks_found", ok);
            if (!ok) yield break;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            CoarseLightNet net = CoarseLightNet.Load(Path.Combine(netDir, "coarse_mid.bin"));
            SpectralNoise.Pair(N, N, NZ, 1, out float[] coarse, out float[] fine, 1.0);
            int n1 = N * T / S, nz1 = NZ / S;
            var c1 = new CoarseBlock { Nx = n1, Ny = n1, Nz = nz1, D = D * S, Mean = new double[n1 * n1 * nz1], Fraction = new double[n1 * n1 * nz1], Clump = new double[n1 * n1 * nz1] };
            double[] beta0 = null;
            var g = new UnitGrid(N, N, NZ, D, periodic: true);
            for (int ti = 0; ti < T; ti++)
                for (int tj = 0; tj < T; tj++)
                {
                    var rng = UnitRandom.For(1, 0xF111, ti, tj);
                    var domes = new List<UnitSphere>(); var one = new List<UnitSphere>();
                    for (int u = 0; u < 600; u++)
                    {
                        double r = Math.Min(50.0 * Math.Pow(1.0 - rng.Next(), -1.0 / 1.8), 700.0);
                        double cx = rng.Next() * N * D, cy = rng.Next() * N * D;
                        one.Clear(); CumulusUnit.Build(ref rng, cx, cy, r, Base, Lid, 0.0, one); domes.AddRange(one);
                    }
                    float[] qf = UnitFill.Empty(g), qr = UnitFill.Empty(g), ext = new float[g.Count];
                    UnitFill.Put(g, domes, qf, qr);
                    UnitFill.Extinction(g, qf, qr, coarse, fine, Base, ext);
                    var b = new double[ext.Length]; for (int i = 0; i < ext.Length; i++) b[i] = ext[i];
                    CoarseBlock cb = CoarseBlock.From(b, N, N, NZ, D, S);
                    for (int i = 0; i < cb.Nx; i++) for (int j = 0; j < cb.Ny; j++) for (int k = 0; k < cb.Nz; k++)
                    {
                        int src = (i * cb.Ny + j) * cb.Nz + k, dst = ((ti * cb.Nx + i) * n1 + tj * cb.Ny + j) * nz1 + k;
                        c1.Mean[dst] = cb.Mean[src]; c1.Fraction[dst] = cb.Fraction[src]; c1.Clump[dst] = cb.Clump[src];
                    }
                    if (ti == 1 && tj == 1) beta0 = b;
                }
            Sink.Info("nested.cpu_fields_ms", watch.ElapsedMilliseconds);
            var march = new NestedMarch
            {
                N0 = N, Nz0 = NZ, D0 = D, X0 = N * D, Y0 = N * D, Beta0 = beta0, Mu0 = Mu0,
                Light0 = LightTwin.Sunlight(beta0, N, N, NZ, D, Mu0), Up0 = LightTwin.ToViewer(beta0, N, N, NZ, D, 0), Means0 = LightTwin.Means(beta0, N, N, NZ, D),
                N1 = n1, Nz1 = nz1, D1 = D * S, C1 = c1, Net1 = net,
                Light1 = LightTwin.Sunlight(c1.Mean, n1, n1, nz1, D * S, Mu0), Up1 = LightTwin.ToViewer(c1.Mean, n1, n1, nz1, D * S, 0),
                Box1 = new[] { LightTwin.BoxMean(c1.Mean, n1, n1, nz1, 3, 3), LightTwin.BoxMean(c1.Mean, n1, n1, nz1, 5, 5), LightTwin.BoxMean(c1.Mean, n1, n1, nz1, 9, 9) },
            };
            double[] cam = { 1.5 * N * D, 1.5 * N * D, 2600.0 };
            double pitch = -8.0 * Math.PI / 180.0;
            double[] fwd = { Math.Cos(pitch), 0.0, Math.Sin(pitch) }, right = { 0.0, -1.0, 0.0 }, up = { -Math.Sin(pitch), 0.0, Math.Cos(pitch) };
            double tanHalf = Math.Tan(30.0 * Math.PI / 180.0);
            const int PW = 160, PH = 90;
            watch.Restart();
            float[] twin = march.Picture(PW, PH, cam, fwd, right, up, tanHalf);
            Sink.Info("nested.cpu_ms_160x90", watch.ElapsedMilliseconds);
            // the GPU's inputs
            var mat = new Material(shader);
            mat.SetFloatArray("_W0", LightNetWeights.W0); mat.SetFloatArray("_B0", LightNetWeights.B0); mat.SetFloatArray("_W1", LightNetWeights.W1);
            mat.SetFloatArray("_B1", LightNetWeights.B1); mat.SetFloatArray("_W2", LightNetWeights.W2); mat.SetFloat("_B2", LightNetWeights.B2[0]);
            mat.SetFloatArray("_Mx", LightNetWeights.Mx); mat.SetFloatArray("_Sx", LightNetWeights.Sx); mat.SetFloat("_Ys", LightNetWeights.Ys);
            var w = new List<float>(); foreach (float[] a in new[] { net.W0, net.B0, net.W1, net.B1, net.W2, net.B2, net.Mx, net.Sx }) w.AddRange(a);
            var cw = new ComputeBuffer(w.Count, 4); cw.SetData(w.ToArray()); mat.SetBuffer("_CW", cw); mat.SetFloat("_CHidden", net.Hidden);
            Sink.Flag("nested.coarse_network_width_16", net.Hidden == 16);
            mat.SetFloatArray("_KW0", net.W0); mat.SetFloatArray("_KB0", net.B0); mat.SetFloatArray("_KW1", net.W1); mat.SetFloatArray("_KB1", net.B1);
            mat.SetFloatArray("_KW2", net.W2); mat.SetFloat("_KB2", net.B2[0]); mat.SetFloatArray("_KMx", net.Mx); mat.SetFloatArray("_KSx", net.Sx);
            mat.SetFloat("_Mu0", (float)Mu0); mat.SetVector("_Sun", new Vector4((float)Math.Sqrt(1 - Mu0 * Mu0), 0f, (float)-Mu0, 0f));
            mat.SetFloat("_F0", (float)NestedMarch.F0);
            mat.SetTexture("_Beta", Vol(beta0, N, NZ)); mat.SetTexture("_Light", Vol(march.Light0, N, NZ)); mat.SetTexture("_Up", Vol(march.Up0, N, NZ));
            for (int b = 1; b < 6; b++) mat.SetTexture("_M" + b, Vol(march.Means0[b], N, NZ));
            mat.SetTexture("_CBeta", Vol(c1.Mean, n1, nz1)); mat.SetTexture("_Frac", Vol(c1.Fraction, n1, nz1)); mat.SetTexture("_Clump", Vol(c1.Clump, n1, nz1));
            mat.SetTexture("_CLight", Vol(march.Light1, n1, nz1)); mat.SetTexture("_CUp", Vol(march.Up1, n1, nz1));
            mat.SetTexture("_CM1", Vol(march.Box1[0], n1, nz1)); mat.SetTexture("_CM2", Vol(march.Box1[1], n1, nz1)); mat.SetTexture("_CM3", Vol(march.Box1[2], n1, nz1));
            mat.SetVector("_N0", new Vector4(N, N, NZ, 0)); mat.SetVector("_N1", new Vector4(n1, n1, nz1, 0)); mat.SetVector("_Fine", new Vector4((float)march.X0, (float)march.Y0, 0, 0));
            mat.SetFloat("_D0", (float)D); mat.SetFloat("_D1", (float)(D * S)); mat.SetFloat("_MaxSteps", march.MaxSteps); mat.SetFloat("_Frame", -1f);
            mat.SetVector("_Cam", V(cam)); mat.SetVector("_Fwd", V(fwd)); mat.SetVector("_Right", V(right)); mat.SetVector("_UpV", V(up)); mat.SetFloat("_TanHalf", (float)tanHalf);
            var small = new RenderTexture(PW, PH, 0, RenderTextureFormat.RFloat) { filterMode = FilterMode.Point }; small.Create();
            mat.SetVector("_Img", new Vector4(PW, PH, 0, 0));
            var cmd = new CommandBuffer { name = "nested" };
            cmd.SetRenderTarget(small); cmd.DrawProcedural(Matrix4x4.identity, mat, 5, MeshTopology.Triangles, 3); Graphics.ExecuteCommandBuffer(cmd);
            float[] gpu = null;
            AsyncGPUReadback.Request(small, 0, TextureFormat.RFloat, r => { if (!r.hasError) gpu = r.GetData<float>().ToArray(); });
            for (int f = 0; f < 120 && gpu == null; f++) yield return Frames(1);
            if (gpu != null)
            {
                double big = 0, diff = 0, sc = 0, sg = 0;
                for (int p = 0; p < gpu.Length; p++) { big = Math.Max(big, twin[p]); diff = Math.Max(diff, Math.Abs(gpu[p] - twin[p])); sc += twin[p]; sg += gpu[p]; }
                Sink.Info("nested.picture_level_cpu", sc / gpu.Length);
                Sink.AtMost("nested.pixel_largest_difference_of_brightest", diff / Math.Max(big, 1e-30), 1e-3);
                Sink.AtMost("nested.level_relative_difference", Math.Abs(sg / sc - 1), 1e-4);
                Save(twin, PW, PH, big, "nested_cpu_160x90.png"); Save(gpu, PW, PH, big, "nested_gpu_160x90.png");
            }
            else Sink.Flag("nested.read_back", false);
            // B4.5 (a): the hardware's linear filter, its error against the twin
            mat.EnableKeyword("UNIT_HWFILTER");
            cmd.Clear(); cmd.SetRenderTarget(small); cmd.DrawProcedural(Matrix4x4.identity, mat, 5, MeshTopology.Triangles, 3); Graphics.ExecuteCommandBuffer(cmd);
            float[] hw = null;
            AsyncGPUReadback.Request(small, 0, TextureFormat.RFloat, r => { if (!r.hasError) hw = r.GetData<float>().ToArray(); });
            for (int f = 0; f < 120 && hw == null; f++) yield return Frames(1);
            if (hw != null)
            {
                double big = 0, diff = 0, sc = 0, sg = 0, rms = 0;
                for (int p = 0; p < hw.Length; p++) { big = Math.Max(big, twin[p]); diff = Math.Max(diff, Math.Abs(hw[p] - twin[p])); sc += twin[p]; sg += hw[p]; }
                for (int p = 0; p < hw.Length; p++) rms += Math.Pow((hw[p] - twin[p]) / Math.Max(big, 1e-30), 2);
                Sink.Info("nested.hw.pixel_largest_difference_of_brightest", diff / Math.Max(big, 1e-30));
                Sink.Info("nested.hw.pixel_rms_difference_of_brightest", Math.Sqrt(rms / hw.Length));
                Sink.Info("nested.hw.level_relative_difference", sg / sc - 1);
            }
            // B4.5 (c): the offset inside the step per pixel and frame: the twin against the GPU for frame 7; then 16 frames at 853 x 480
            // (hardware filter) averaged, as the temporal rig would, saved beside the picture without offset
            mat.DisableKeyword("UNIT_HWFILTER");
            march.Frame = 7; mat.SetFloat("_Frame", 7f);
            float[] twinJ = march.Picture(PW, PH, cam, fwd, right, up, tanHalf);
            cmd.Clear(); cmd.SetRenderTarget(small); cmd.DrawProcedural(Matrix4x4.identity, mat, 5, MeshTopology.Triangles, 3); Graphics.ExecuteCommandBuffer(cmd);
            float[] gj = null;
            AsyncGPUReadback.Request(small, 0, TextureFormat.RFloat, r => { if (!r.hasError) gj = r.GetData<float>().ToArray(); });
            for (int f = 0; f < 120 && gj == null; f++) yield return Frames(1);
            if (gj != null)
            {
                double big = 0, diff = 0; for (int p = 0; p < gj.Length; p++) { big = Math.Max(big, twinJ[p]); diff = Math.Max(diff, Math.Abs(gj[p] - twinJ[p])); }
                Sink.AtMost("nested.offset.pixel_largest_difference_of_brightest", diff / Math.Max(big, 1e-30), 1e-3);
            }
            {
                mat.EnableKeyword("UNIT_HWFILTER");
                var big2 = new RenderTexture(853, 480, 0, RenderTextureFormat.RFloat) { filterMode = FilterMode.Point }; big2.Create();
                mat.SetVector("_Img", new Vector4(853, 480, 0, 0));
                var acc = new double[853 * 480]; float[] one1 = null;
                for (int fr = 0; fr < 16; fr++)
                {
                    mat.SetFloat("_Frame", fr);
                    cmd.Clear(); cmd.SetRenderTarget(big2); cmd.DrawProcedural(Matrix4x4.identity, mat, 5, MeshTopology.Triangles, 3); Graphics.ExecuteCommandBuffer(cmd);
                    float[] pic = null;
                    AsyncGPUReadback.Request(big2, 0, TextureFormat.RFloat, r => { if (!r.hasError) pic = r.GetData<float>().ToArray(); });
                    for (int f = 0; f < 120 && pic == null; f++) yield return Frames(1);
                    if (pic == null) continue;
                    if (fr == 0) one1 = pic;
                    for (int p = 0; p < pic.Length; p++) acc[p] += pic[p] / 16.0;
                }
                double mx = 0; foreach (double v in acc) mx = Math.Max(mx, v);
                var accf = new float[acc.Length]; for (int p = 0; p < acc.Length; p++) accf[p] = (float)acc[p];
                Save(accf, 853, 480, mx, "nested_offset_16frames_853x480.png");
                if (one1 != null) Save(one1, 853, 480, mx, "nested_offset_1frame_853x480.png");
                big2.Release();
                mat.SetFloat("_Frame", -1f); mat.DisableKeyword("UNIT_HWFILTER");
            }
            // B4.5: where the time goes (853 x 480 only), each its own shader variant: 0 as built, 1 the hardware filter, 2 + no coarse
            // network, 3 + no netg either
            foreach (float hwf in new[] { 0f, 1f, 2f, 3f })
            foreach (Vector2Int size in new[] { new Vector2Int(853, 480), new Vector2Int(1707, 960) })
            {
                if (hwf > 0.5f) mat.EnableKeyword("UNIT_HWFILTER"); else mat.DisableKeyword("UNIT_HWFILTER");
                mat.DisableKeyword("UNIT_COST_NOCOARSE"); mat.DisableKeyword("UNIT_COST_NONETS");
                if (hwf > 2.5f) mat.EnableKeyword("UNIT_COST_NONETS"); else if (hwf > 1.5f) mat.EnableKeyword("UNIT_COST_NOCOARSE");
                if (hwf > 0.5f && size.x > 853) continue;
                var rt = new RenderTexture(size.x, size.y, 0, RenderTextureFormat.RFloat) { filterMode = FilterMode.Point }; rt.Create();
                mat.SetVector("_Img", new Vector4(size.x, size.y, 0, 0));
                if (WeatherGpuTimer.Start())
                {
                    var timed = new CommandBuffer { name = "nested timed" };
                    Cam.AddCommandBuffer(CameraEvent.AfterEverything, timed);
                    var ms = new List<double>(); var seg = new float[8];
                    for (int f = 0; f < 630 && ms.Count < 60; f++)
                    {
                        timed.Clear();
                        WeatherGpuTimer.Mark(timed, WeatherGpuTimer.SlabStart);
                        timed.SetRenderTarget(rt); timed.DrawProcedural(Matrix4x4.identity, mat, 5, MeshTopology.Triangles, 3);
                        WeatherGpuTimer.Mark(timed, WeatherGpuTimer.SlabMarched);
                        WeatherGpuTimer.Mark(timed, WeatherGpuTimer.SlabComposited);
                        yield return Frames(1);
                        if (f < 30 || !WeatherGpuTimer.Read(seg, out float total, out int number)) continue;
                        float m = seg[WeatherGpuTimer.SlabMarched - WeatherGpuTimer.SlabStart];
                        if (m >= 0f) ms.Add(m);
                    }
                    Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, timed);
                    ms.Sort();
                    string[] tags = { "", "hw.", "hw_nocoarse.", "hw_nonets." };
                    Sink.Info("nested." + tags[(int)hwf] + "gpu_ms_" + size.x + "x" + size.y, ms.Count > 0 ? ms[ms.Count / 2] : double.NaN);
                }
                if (size.x == 853 && hwf < 0.5f)
                {
                    float[] pic = null;
                    AsyncGPUReadback.Request(rt, 0, TextureFormat.RFloat, r => { if (!r.hasError) pic = r.GetData<float>().ToArray(); });
                    for (int f = 0; f < 120 && pic == null; f++) yield return Frames(1);
                    if (pic != null) { double mx = 0; foreach (float v in pic) mx = Math.Max(mx, v); Save(pic, size.x, size.y, mx, "nested_gpu_853x480.png"); }
                }
                rt.Release();
            }
            cw.Release();
        }

        private static Vector4 V(double[] v) => new Vector4((float)v[0], (float)v[1], (float)v[2], 0f);

        private void Save(float[] img, int w, int h, double brightest, string name)
        {
            var tex = new Texture2D(w, h, TextureFormat.RGB24, false); var px = new Color32[w * h];
            for (int y = 0; y < h; y++) for (int x = 0; x < w; x++)
            {
                byte g = (byte)(255.0 * Math.Sqrt(Math.Max(0.0, Math.Min(1.0, img[y * w + x] / Math.Max(brightest, 1e-30)))));
                px[(h - 1 - y) * w + x] = new Color32(g, g, g, 255);
            }
            tex.SetPixels32(px); tex.Apply();
            File.WriteAllBytes(Path.Combine(Output, name), tex.EncodeToPNG());
        }

        private static Texture3D Vol(double[] cpu, int n, int nz)
        {
            var t = new Texture3D(n, n, nz, TextureFormat.RFloat, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
            var data = new float[n * n * nz];
            for (int i = 0; i < n; i++) for (int j = 0; j < n; j++) for (int k = 0; k < nz; k++) data[(k * n + j) * n + i] = (float)cpu[(i * n + j) * nz + k];
            t.SetPixelData(data, 0); t.Apply(false, false);
            return t;
        }
    }
}
