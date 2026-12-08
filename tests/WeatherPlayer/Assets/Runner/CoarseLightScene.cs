using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using ReDefinition.Atmospheres;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // BUILD CHECK B4.4b (AKTUELLER-PLAN H; -mode scene -scene coarse-light): the coarse light's factor on the GPU (pass 4 of
    // Hidden/ReDefinition/Atmospheres/UnitLight) against the C# twin (CoarseLight.Features + CoarseLightNet) on unit-fill's field averaged
    // to 160 m (the network "Mid") and 640 m ("Mid") cells, the sun at 30 degrees, the four axis views; the log factor per cloudy coarse
    // cell compared. The networks are read from the repository's .local/work/von-null/coarse (coarse_export.py).
    [WeatherScene("coarse-light")]
    public sealed class CoarseLightScene : WeatherSceneBase
    {
        private const int N = 256, NZ = 88;
        private const double D = 40.0, Base = 520.0, Lid = 2250.0, Mu0 = 0.5;

        public override IEnumerator Run()
        {
            Shader shader = Shader.Find("Hidden/ReDefinition/Atmospheres/UnitLight");
            string netDir = Path.GetFullPath(Path.Combine(Application.dataPath, "../../../.local/work/von-null/coarse"));
            bool ok = shader != null && File.Exists(Path.Combine(netDir, "coarse_mid.bin"));
            Sink.Flag("coarselight.shader_and_networks_found", ok);
            if (!ok) yield break;
            CoarseLightNet net = CoarseLightNet.Load(Path.Combine(netDir, "coarse_mid.bin"));
            var mat = new Material(shader);
            // the fine field (as unit-fill, 88 layers)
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
            // the network's weights as one buffer
            var w = new List<float>(); foreach (float[] a in new[] { net.W0, net.B0, net.W1, net.B1, net.W2, net.B2, net.Mx, net.Sx }) w.AddRange(a);
            var cw = new ComputeBuffer(w.Count, 4); cw.SetData(w.ToArray());
            mat.SetBuffer("_CW", cw); mat.SetFloat("_CHidden", net.Hidden); mat.SetFloat("_Mu0", (float)Mu0);
            mat.SetVector("_Sun", new Vector4((float)Math.Sqrt(1 - Mu0 * Mu0), 0f, (float)-Mu0, 0f));
            double worst = 0; int compared = 0;
            foreach (int s in new[] { 4, 16 })
            {
                CoarseBlock cb = CoarseBlock.From(beta, N, N, NZ, D, s);
                double[] light = LightTwin.Sunlight(cb.Mean, cb.Nx, cb.Ny, cb.Nz, cb.D, Mu0);
                int nx = cb.Nx, nz = cb.Nz;
                Texture3D tMean = Vol(cb.Mean, nx, nz), tFrac = Vol(cb.Fraction, nx, nz), tClump = Vol(cb.Clump, nx, nz), tLight = Vol(light, nx, nz);
                var rtA = Rt(nx, nz); var rtB = Rt(nx, nz); var rtOut = Rt(nx, nz);
                var rtM = new RenderTexture[4]; for (int b = 1; b < 4; b++) rtM[b] = Rt(nx, nz);
                mat.SetVector("_N", new Vector4(nx, nx, nz, 0)); mat.SetFloat("_D", (float)cb.D);
                mat.SetTexture("_Beta", tMean); mat.SetTexture("_Frac", tFrac); mat.SetTexture("_Clump", tClump); mat.SetTexture("_Light", tLight);
                for (int b = 1; b < 4; b++) mat.SetTexture("_M" + b, rtM[b]);
                var cmd = new CommandBuffer { name = "coarse-light" };
                for (int b = 1; b < 4; b++)
                {
                    int size = CoarseLight.Boxes[b - 1];
                    Slices(cmd, mat, 0, rtA, tMean, 0, size, nz); Slices(cmd, mat, 0, rtB, rtA, 1, size, nz); Slices(cmd, mat, 0, rtM[b], rtB, 2, size, nz);
                }
                Graphics.ExecuteCommandBuffer(cmd);
                for (int v = 0; v < 4; v++)
                {
                    double[] dv = LightTwin.Views[v];
                    mat.SetVector("_View", new Vector4((float)dv[0], (float)dv[1], (float)dv[2], 0f)); mat.SetFloat("_ViewIndex", v);
                    cmd.Clear(); Slices(cmd, mat, 4, rtOut, null, 0, 1, nz); Graphics.ExecuteCommandBuffer(cmd);
                    float[] got = null;
                    AsyncGPUReadback.Request(rtOut, 0, 0, nx, 0, nx, 0, nz, TextureFormat.RFloat, r =>
                    {
                        if (r.hasError) return;
                        got = new float[nx * nx * nz];
                        for (int k = 0; k < nz; k++) { NativeArray<float> layer = r.GetData<float>(k); for (int j = 0; j < nx; j++) for (int i = 0; i < nx; i++) got[(i * nx + j) * nz + k] = layer[j * nx + i]; }
                    });
                    for (int f = 0; f < 120 && got == null; f++) yield return Frames(1);
                    if (got == null) { Sink.Flag("coarselight.read_back", false); continue; }
                    float[] x = CoarseLight.Features(cb, Mu0, v, light, out int[] cells);
                    var h1 = new double[net.Hidden]; var h2 = new double[net.Hidden];
                    for (int r = 0; r < cells.Length; r++) { worst = Math.Max(worst, Math.Abs(got[cells[r]] - net.LogFactor(x, r * CoarseLight.Inputs, h1, h2))); compared++; }
                }
                Sink.Info("coarselight.cells_" + (int)cb.D + "m", cells0(cb));
            }
            Sink.Info("coarselight.compared", compared);
            Sink.AtMost("coarselight.log_factor_largest_difference", worst, 1e-3);
            cw.Release();
        }

        private static int cells0(CoarseBlock cb) { int n = 0; foreach (double m in cb.Mean) if (m > 1e-5) n++; return n; }

        private static RenderTexture Rt(int n, int nz)
        {
            var rt = new RenderTexture(n, n, 0, RenderTextureFormat.RFloat) { dimension = TextureDimension.Tex3D, volumeDepth = nz, filterMode = FilterMode.Point };
            rt.Create(); return rt;
        }

        private static void Slices(CommandBuffer cmd, Material mat, int pass, RenderTexture target, Texture input, int axis, int size, int nz)
        {
            if (input != null) cmd.SetGlobalTexture("_In", input);
            cmd.SetGlobalFloat("_Axis", axis); cmd.SetGlobalFloat("_Size", size);
            for (int k = 0; k < nz; k++)
            {
                cmd.SetRenderTarget(target, 0, CubemapFace.Unknown, k);
                cmd.SetGlobalFloat("_Slice", k);
                cmd.DrawProcedural(Matrix4x4.identity, mat, pass, MeshTopology.Triangles, 3);
            }
        }

        private static Texture3D Vol(double[] cpu, int n, int nz)
        {
            var t = new Texture3D(n, n, nz, TextureFormat.RFloat, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Repeat };
            var data = new float[n * n * nz];
            for (int i = 0; i < n; i++) for (int j = 0; j < n; j++) for (int k = 0; k < nz; k++) data[(k * n + j) * n + i] = (float)cpu[(i * n + j) * nz + k];
            t.SetPixelData(data, 0); t.Apply(false, false);
            return t;
        }
    }
}
