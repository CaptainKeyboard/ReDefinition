using System;
using System.Collections;
using System.Collections.Generic;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.Sites;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // S0 package P04, T3 for variant (i) (P3-v4 3.4 T3; P9-v4 3.4 unit-cost method): GPU time per field query near / mid, and of P03's Cu
    // site query near / mid / orbit nadir, at D2's internal resolution 1707 x 960 (Medium 1440p), 64 queries per pixel, >= 1 000 timed frames
    // per cell, the empty kernel subtracted; the proxy's timestamp queries (WeatherGpuTimer) bracket one full-screen pass per frame.
    // Field: P03's painted STUB I1 (west patch Cu 0.3, east patch closed Sc deck; "stub", scaffolding only, never acceptance/T1/T0/M2).
    // Also a parity pass: 4 096 query points on the GPU against the CPU twin (ProceduralQuery).
    // -mode scene -scene s0-field-query-cost. Output lines p04.<view>.<pass>.{ms_median,ms_mean,ms_p99,frames,ps_per_query} and p04.parity.*.
    // The variant-(i) cells only (parity, then the empty and query_i passes of every view): -scene s0-field-query-cost-i (fix round 1 of P04).
    [WeatherScene("s0-field-query-cost-i")]
    public sealed class S0FieldQueryOnlyCostScene : S0FieldQueryCostScene
    {
        protected override int[] Passes { get { return new[] { 0, 1 }; } }
    }

    [WeatherScene("s0-field-query-cost")]
    public class S0FieldQueryCostScene : WeatherSceneBase
    {
        // The timed passes (indices into PassNames); pass 0 (empty) first.
        protected virtual int[] Passes { get { return new[] { 0, 1, 2, 3 }; } }

        private new const int Width = 1707;
        private new const int Height = 960;
        private const int Samples = 64, Warm = 30, Frames1000 = 1000, TileSize = 128;
        private const float ThetaDisp = 0.727e-3f;
        private static readonly string[] PassNames = { "empty", "query_i", "site", "full" };

        private const double HomeRadiusM = 600000.0;
        private const double HomeSiderealDayS = 21549.425183089825;
        private const double HomeSurfacePressureKpa = 101.324996948242;

        private static readonly double[] HomeSurfaceK =
        {
            240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
            305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
        };

        private struct View
        {
            internal string Name;
            internal Vector3 Pos, Fwd, Right, Up;
            internal float TanX, TanY, ShellLo, ShellHi, TNear, TFar;
        }

        private static View Make(string name, Vector3 pos, Vector3 fwd, Vector3 upHint, float tanY, float lo, float hi, float tNear, float tFar)
        {
            fwd.Normalize();
            Vector3 right = Vector3.Cross(fwd, upHint).normalized;
            Vector3 up = Vector3.Cross(right, fwd).normalized;
            return new View { Name = name, Pos = pos, Fwd = fwd, Right = right, Up = up, TanY = tanY, TanX = tanY * Width / Height, ShellLo = lo, ShellHi = hi, TNear = tNear, TFar = tFar };
        }

        public override IEnumerator Run()
        {
            Shader shader = Shader.Find("Hidden/ReDefinition/S0FieldQueryCost");
            bool ready = shader != null && shader.isSupported && WeatherGpuTimer.Start();
            Sink.Flag("cost_timers_available", ready);
            if (!ready) yield break;

            var watch = System.Diagnostics.Stopwatch.StartNew();
            ScaleSheet sheet = ScaleSheet.ForHomeBody(HomeRadiusM, HomeSiderealDayS, true, true, HomeSurfacePressureKpa, VerticalScaleVariant.WidthHorizontalSv30);
            StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(HomeSurfaceK).ColumnAt(StubPlace.LatitudeDeg));
            ProceduralField field = ProceduralField.ForStub(stub, TileSize, 16384, 20000, 0x50345030u);
            ActivationTable table = ActivationTable.Build(CumulusPopulation.Standard, 0x7a1b1e5U, CumulusField.GroupCu, 800, 1);
            float spacing = CumulusPopulation.Standard.SpacingM(sheet);
            Sink.Info("p04.cpu_build_s", watch.Elapsed.TotalSeconds);
            Debug.Log("WEATHERPLAYER stub I1 (" + StubI1.Label + "): " + StubPlace.ViewDataLine);
            yield return Frames(1);

            var mat = new Material(shader);
            var textures = new List<UnityEngine.Object>();
            Bind(mat, field, textures);
            var q = new ComputeBuffer(table.Q.Length, 4);
            q.SetData(table.Q);
            mat.SetBuffer("_QTable", q);
            mat.SetVector("_Sites", new Vector4(StubI1.Seed, 0f, spacing, ThetaDisp));
            Sink.Info("p04.cu_spacing_m", spacing);
            Sink.Info("p04.q_at_0.3", table.Probability(0.3f));

            // ---------------------------------------------------------------- parity: GPU query vs the CPU twin at 4 096 points
            const int pn = 64;
            var pts = new Vector4[pn * pn];
            var rng = new System.Random(41);
            for (int i = 0; i < pts.Length; i++)
            {
                float x = (float)(rng.NextDouble() * 41000.0 - 20500.0), y = (float)(rng.NextDouble() * 21000.0 - 10500.0);
                if (i % 4 == 0) x = (float)(rng.NextDouble() * 600.0 - 300.0); // the two-genus band
                pts[i] = new Vector4(x, y, (float)(100.0 + rng.NextDouble() * 300.0), (float)Math.Exp(Math.Log(0.1) + rng.NextDouble() * Math.Log(1000.0)));
            }
            var pbuf = new ComputeBuffer(pts.Length, 16);
            pbuf.SetData(pts);
            mat.SetBuffer("_Points", pbuf);
            mat.SetVector("_Target", new Vector4(pn, pn, 0f, 0f));
            var prt = new RenderTexture(pn, pn, 0, RenderTextureFormat.ARGBFloat) { name = "p04 parity" };
            prt.Create();
            Graphics.Blit(null, prt, mat, 4);
            var read = new Texture2D(pn, pn, TextureFormat.RGBAFloat, false, true);
            RenderTexture.active = prt;
            read.ReadPixels(new Rect(0, 0, pn, pn), 0, 0);
            read.Apply();
            RenderTexture.active = null;
            Color[] gpu = read.GetPixels();
            var dC = new List<double>();
            var dK = new List<double>();
            var dR = new List<double>();
            var dRw = new List<double>();
            var dO = new List<double>();
            int countMismatch = 0, fetch9 = 0, fetch13 = 0;
            for (int i = 0; i < pts.Length; i++)
            {
                QueryResult t = field.Query.Sample(pts[i].x, pts[i].y, pts[i].z, pts[i].w, pts[i].w, 0f, 0f, -1f, FieldMotion.Static);
                if (t.Fetches == 9) fetch9++;
                if (t.Fetches == 13) fetch13++;
                Color g = gpu[i];
                int gCount = (int)Math.Floor(g.a / 10f + 0.05f);
                if (gCount != t.Count) { countMismatch++; continue; }
                if (t.Count == 0) continue;
                dC.Add(Math.Abs(g.r - t.P0.CTex));
                dK.Add(Math.Abs(g.g - t.P0.KIn) / Math.Max(1e-3, t.P0.Kappa));
                dR.Add(Math.Abs(g.b - t.P0.R));
                dRw.Add(t.P0.CTex * Math.Abs(g.b - t.P0.R));
                dO.Add(Math.Abs(g.a - 10f * gCount - t.P0.CObj));
            }
            Sink.Info("p04.parity.count_mismatches", countMismatch);
            Sink.Info("p04.parity.points_compared", dC.Count);
            Percentiles("p04.parity.abs_ctex", dC);
            Percentiles("p04.parity.rel_kin", dK);
            Percentiles("p04.parity.abs_r", dR);
            Percentiles("p04.parity.ctex_weighted_abs_r", dRw);
            Percentiles("p04.parity.abs_cobj", dO);
            Sink.Info("p04.parity.points_9_fetches", fetch9);
            Sink.Info("p04.parity.points_13_fetches", fetch13);
            prt.Release();

            // ---------------------------------------------------------------- timing
            float tan30 = Mathf.Tan(30f * Mathf.Deg2Rad);
            var views = new[]
            {
                Make("near_cu", new Vector3(-10000f, 0f, 250f), new Vector3(1f, 0f, 0f), Vector3.forward, tan30, 150f, 350f, 20f, 2000f),
                Make("near_sc", new Vector3(10000f, 0f, 280f), new Vector3(1f, 0f, 0f), Vector3.forward, tan30, 150f, 350f, 20f, 2000f),
                Make("mid", new Vector3(0f, -10000f, 3000f), new Vector3(0f, 1f, -1f), Vector3.forward, tan30, 150f, 350f, 0f, 1e5f),
                Make("orbit_nadir", new Vector3(-10000f, 0f, 100000f), new Vector3(0f, 0f, -1f), Vector3.up, 9000f / 100000f * Height / Width, 150f, 350f, 0f, 1e6f),
            };
            var rt = new RenderTexture(Width, Height, 0, RenderTextureFormat.ARGBHalf) { name = "p04 cost target" };
            rt.Create();
            var cmd = new CommandBuffer { name = "p04 field query cost" };
            Cam.AddCommandBuffer(CameraEvent.AfterEverything, cmd);
            var segments = new float[8];
            double queries = (double)Width * Height * Samples;
            foreach (View v in views)
            {
                mat.SetVector("_CamPos", v.Pos);
                mat.SetVector("_CamRight", new Vector4(v.Right.x, v.Right.y, v.Right.z, v.TanX));
                mat.SetVector("_CamUp", new Vector4(v.Up.x, v.Up.y, v.Up.z, v.TanY));
                mat.SetVector("_CamFwd", v.Fwd);
                mat.SetVector("_Shell", new Vector4(v.ShellLo, v.ShellHi, v.TNear, v.TFar));
                double emptyMedian = double.NaN;
                foreach (int pass in Passes)
                {
                    var ms = new List<double>();
                    for (int i = 0; i < Warm + 3 * Frames1000 && ms.Count < Frames1000; i++)
                    {
                        cmd.Clear();
                        WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabStart);
                        cmd.Blit(null, rt, mat, pass);
                        WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabMarched);
                        yield return Frames(1);
                        float total;
                        int number;
                        if (i < Warm || !WeatherGpuTimer.Read(segments, out total, out number)) continue;
                        float m = segments[WeatherGpuTimer.SlabMarched - WeatherGpuTimer.SlabStart];
                        if (m >= 0f) ms.Add(m);
                    }
                    ms.Sort();
                    double sum = 0;
                    foreach (double x in ms) sum += x;
                    string key = "p04." + v.Name + "." + PassNames[pass];
                    double median = ms.Count > 0 ? ms[ms.Count / 2] : double.NaN;
                    Sink.Info(key + ".frames", ms.Count);
                    Sink.Info(key + ".ms_median", median);
                    Sink.Info(key + ".ms_mean", ms.Count > 0 ? sum / ms.Count : double.NaN);
                    Sink.Info(key + ".ms_p99", ms.Count > 0 ? ms[Math.Min(ms.Count - 1, (int)(ms.Count * 0.99))] : double.NaN);
                    if (pass == 0)
                        emptyMedian = median;
                    else
                        Sink.Info(key + ".ps_per_query", (median - emptyMedian) * 1e9 / queries);
                }
            }
            Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, cmd);
            rt.Release();
            q.Release();
            pbuf.Release();
            foreach (UnityEngine.Object o in textures) UnityEngine.Object.Destroy(o);
            Sink.Flag("cost_run_completed", true);
        }

        // p50 / p90 / p95 / p99 / max of a list (nearest rank).
        private void Percentiles(string key, List<double> values)
        {
            values.Sort();
            if (values.Count == 0)
            {
                Sink.Info(key + ".count", 0);
                return;
            }
            foreach (int p in new[] { 50, 90, 95, 99 })
                Sink.Info(key + ".p" + p, values[Math.Min(values.Count - 1, (int)Math.Ceiling(p / 100.0 * values.Count) - 1)]);
            Sink.Info(key + ".max", values[values.Count - 1]);
        }

        // ---------------------------------------------------------------- upload (the host packing P07 takes over)

        private static void Bind(Material mat, ProceduralField f, List<UnityEngine.Object> owned)
        {
            TextureOctaves o = f.Octaves;
            mat.SetTexture("_FqTileCoarse", Tile(o.Coarse, owned));
            mat.SetTexture("_FqTileFine", Tile(o.Fine, owned));
            FieldMaps m = f.Maps;
            mat.SetTexture("_FqKeyA", MapArray(m.KeyA, m.Nx, m.Ny, owned));
            mat.SetTexture("_FqKeyB", MapArray(m.KeyB, m.Nx, m.Ny, owned));
            mat.SetTexture("_FqType", MapArray(m.Type, m.Nx, m.Ny, owned));
            Texture2D part = Raw(m.Partition, m.Nx, m.Ny, TextureFormat.RGHalf, FilterMode.Point);
            owned.Add(part);
            mat.SetTexture("_FqPartition", part);
            Texture2D knee = Raw(f.Knee.Rgba, KneeTable.Columns, KneeTable.Rows, TextureFormat.RGBAHalf, FilterMode.Bilinear);
            owned.Add(knee);
            mat.SetTexture("_FqKnee", knee);

            mat.SetVector("_FqMap", new Vector4(m.OriginXM, m.OriginYM, 1f / m.TexelM, 0f));
            mat.SetVector("_FqMapSize", new Vector4(m.Nx, m.Ny, 1f / (m.TexelM * m.Nx), 1f / (m.TexelM * m.Ny)));
            mat.SetVector("_FqTile", new Vector4(1f / o.CoarsePeriodM, 1f / o.FinePeriodM, 1f / o.CoarseCellM, 1f / o.FineCellM));
            mat.SetVector("_FqTileLevels", new Vector4(o.Coarse.Levels - 1, o.Fine.Levels - 1, 0f, 0f));
            mat.SetVector("_FqScaleC", V(o.Coarse.Scale));
            mat.SetVector("_FqBiasC", V(o.Coarse.Bias));
            mat.SetVector("_FqScaleF", V(o.Fine.Scale));
            mat.SetVector("_FqBiasF", V(o.Fine.Bias));
            mat.SetVectorArray("_FqVarC", Variances(o.Coarse.MipVariance, o.Coarse.Levels));
            mat.SetVectorArray("_FqVarF", Variances(o.Fine.MipVariance, o.Fine.Levels));
            mat.SetVectorArray("_FqCovC", Variances(o.Coarse.MipCovariance, o.Coarse.Levels));
            mat.SetVectorArray("_FqCovF", Variances(o.Fine.MipCovariance, o.Fine.Levels));
            mat.SetVectorArray("_FqMeanC", Variances(o.Coarse.MeanOffset, o.Coarse.Levels));
            mat.SetVectorArray("_FqMeanF", Variances(o.Fine.MeanOffset, o.Fine.Levels));
            FieldMotion st = FieldMotion.Static;
            float norm = 1f / Mathf.Sqrt(Mathf.Max(st.WA * st.WA + st.WB * st.WB, 1e-12f));
            mat.SetVector("_FqPhaseA", new Vector4(st.DAx, st.DAy, st.DAz, st.WA * norm));
            mat.SetVector("_FqShiftA", new Vector4(st.ShiftAx, st.ShiftAy, st.ShiftAz, 0f));
            mat.SetVector("_FqPhaseB", new Vector4(st.DBx, st.DBy, st.DBz, st.WB * norm));
            mat.SetVector("_FqShiftB", new Vector4(st.ShiftBx, st.ShiftBy, st.ShiftBz, 0f));
            mat.SetVector("_FqKeyOffsets", new Vector4(st.KeyAx, st.KeyAy, st.KeyBx, st.KeyBy));
            mat.SetVector("_FqKeyWeight", new Vector4(st.KeyW, 0f, 0f, 0f));
            var ampC = new Vector4[10];
            var ampF = new Vector4[10];
            var gen = new Vector4[10];
            for (int g = 0; g < 10; g++)
            {
                GenusTexture t = f.Genera[g];
                if (t == null) continue;
                ampC[g] = new Vector4(t.Amplitudes[0], t.Amplitudes[1], t.Amplitudes[2], t.Amplitudes[3]);
                ampF[g] = new Vector4(t.Amplitudes[4], t.Amplitudes[5], t.Amplitudes[6], t.Amplitudes[7]);
                gen[g] = new Vector4((int)t.Kind, 1f / t.KneeWidth, t.LParCapM, 0f);
            }
            mat.SetVectorArray("_FqAmpC", ampC);
            mat.SetVectorArray("_FqAmpF", ampF);
            mat.SetVectorArray("_FqGenus", gen);
            mat.SetVector("_FqKneeCoord", new Vector4(KneeTable.XRange, KneeTable.UMax, KneeTable.Columns, KneeTable.Rows));
        }

        private static Vector4 V(float[] a)
        {
            return new Vector4(a[0], a[1], a[2], a[3]);
        }

        // Per-level values [channel][level] as 8 float4 (channels in xyzw).
        private static Vector4[] Variances(float[][] perChannel, int levels)
        {
            var v = new Vector4[8];
            for (int k = 0; k < 8; k++)
            {
                int l = Math.Min(k, levels - 1);
                v[k] = new Vector4(perChannel[0][l], perChannel[1][l], perChannel[2][l], perChannel[3][l]);
            }
            return v;
        }

        private static Texture3D Tile(WaveletNoiseTile t, List<UnityEngine.Object> owned)
        {
            var tex = new Texture3D(t.Size, t.Size, t.Size, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Trilinear };
            for (int k = 0; k < t.Levels; k++)
                tex.SetPixelData(t.Mips[k], k);
            tex.Apply(false, true);
            owned.Add(tex);
            return tex;
        }

        // One RGBAHalf slice per genus: each slice uploaded as a Texture2D and copied on the GPU (Graphics.CopyTexture), bytes unchanged.
        private static Texture2DArray MapArray(float[][] slices, int nx, int ny, List<UnityEngine.Object> owned)
        {
            var tex = new Texture2DArray(nx, ny, slices.Length, TextureFormat.RGBAHalf, false, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            for (int s = 0; s < slices.Length; s++)
            {
                Texture2D slice = Raw(slices[s], nx, ny, TextureFormat.RGBAHalf, FilterMode.Bilinear);
                Graphics.CopyTexture(slice, 0, 0, tex, s, 0);
                UnityEngine.Object.Destroy(slice);
            }
            owned.Add(tex);
            return tex;
        }

        private static Texture2D Raw(float[] values, int nx, int ny, TextureFormat format, FilterMode filter)
        {
            var bytes = new byte[values.Length * 2];
            for (int i = 0; i < values.Length; i++)
            {
                ushort h = HalfPrecision.ToBits(values[i]);
                bytes[2 * i] = (byte)(h & 0xff);
                bytes[2 * i + 1] = (byte)(h >> 8);
            }
            var tex = new Texture2D(nx, ny, format, false, true) { filterMode = filter, wrapMode = TextureWrapMode.Clamp };
            tex.LoadRawTextureData(bytes);
            tex.Apply(false, false);
            return tex;
        }
    }
}
