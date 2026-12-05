using System;
using System.Collections;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.Sites;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // S0 package P04b, DESIGN STUDY of the Cu site query cost (player only; nothing here is product code). Same harness as P04's T3
    // (S0FieldQueryCostScene): 1707 x 960, 64 samples per pixel over the cloud shell, w_f = 0.727 mrad x t, >= 1 000 timed frames per cell
    // after 30 warm-up frames, the proxy's timestamp queries around one full-screen pass, the empty kernel subtracted; same four views.
    // Field: P03's painted STUB I1 ("stub", scaffolding only, never acceptance/T1/T0/M2), Cu record from keyframe A.
    // Candidates (shader Hidden/ReDefinition/S0SiteStudy): REF = P03's CloudSitesCumulusSample; (a) record block once per sample; (e) exact
    // overlap fast paths; (b) per-cell lists of the active sites (built here on the CPU); (c) PCP at the footprint level + vertical rule.
    // Two record maps: "map125" = P04's Cu slice (125 m texels), "mapL2" = the same field resampled at grid L2's 0.92 km texels (P2-v4 6, the
    // finest production I1 texel; the record block of (a) is sized for it).
    // -mode scene -scene s0-site-study. Output lines p04b.*.
    [WeatherScene("s0-site-study")]
    public sealed class S0SiteStudyScene : WeatherSceneBase
    {
        private new const int Width = 1707;
        private new const int Height = 960;
        private const int Samples = 64, Warm = 30, Frames1000 = 1000;
        private const float ThetaDisp = 0.727e-3f;
        private const float L2TexelM = 920f;
        private const int ValuePass = 7;
        private static readonly string[] PassNames = { "empty", "ref", "a", "a_e", "b", "b_e", "c_pcp" };

        private const double HomeRadiusM = 600000.0;
        private const double HomeSiderealDayS = 21549.425183089825;
        private const double HomeSurfacePressureKpa = 101.324996948242;

        private static readonly double[] HomeSurfaceK =
        {
            240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
            305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
        };

        [StructLayout(LayoutKind.Sequential)]
        private struct StudySite
        {
            public float X, Y, Cos, Sin;
            public float Major, Minor, Base, Top;
            public float Kappa;
            public int Sx0, Sy0;
            public float Pad;
        }

        private struct View
        {
            internal string Name;
            internal Vector3 Pos, Fwd, Right, Up;
            internal float TanX, TanY, ShellLo, ShellHi, TNear, TFar;
        }

        // A record map: RGBA per texel (amount, base, top, kappa), half-rounded as the GPU sees it.
        private sealed class RecordMap
        {
            internal string Name;
            internal float X0, Y0, Texel;
            internal int Nx, Ny;
            internal float[] Rgba;

            // Twin of the hardware bilinear clamp sample (texel centres at (i + 1/2) texels).
            internal void Bilinear(float x, float y, float[] o)
            {
                float gx = (x - X0) / Texel - 0.5f, gy = (y - Y0) / Texel - 0.5f;
                int ix = (int)Math.Floor(gx), iy = (int)Math.Floor(gy);
                float fx = gx - ix, fy = gy - iy;
                o[0] = o[1] = o[2] = o[3] = 0f;
                for (int dy = 0; dy < 2; dy++)
                for (int dx = 0; dx < 2; dx++)
                {
                    int t = Clamp(iy + dy, Ny - 1) * Nx + Clamp(ix + dx, Nx - 1);
                    float w = (dx == 0 ? 1f - fx : fx) * (dy == 0 ? 1f - fy : fy);
                    for (int c = 0; c < 4; c++)
                        o[c] += w * Rgba[t * 4 + c];
                }
            }
        }

        // The per-cell lists of (b).
        private sealed class SiteLists
        {
            internal int Gx0, Gy0, Nx, Ny;
            internal uint[] Heads;
            internal StudySite[] Entries;
            internal int ActiveSites, MaxPerCell;
            internal List<StudySite>[] PerCell;
        }

        private static int Clamp(int i, int hi)
        {
            return i < 0 ? 0 : (i > hi ? hi : i);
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
            Shader shader = Shader.Find("Hidden/ReDefinition/S0SiteStudy");
            bool ready = shader != null && shader.isSupported && WeatherGpuTimer.Start();
            Sink.Flag("cost_timers_available", ready);
            if (!ready) yield break;

            var watch = System.Diagnostics.Stopwatch.StartNew();
            ScaleSheet sheet = ScaleSheet.ForHomeBody(HomeRadiusM, HomeSiderealDayS, true, true, HomeSurfacePressureKpa, VerticalScaleVariant.WidthHorizontalSv30);
            StubI1 stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(HomeSurfaceK).ColumnAt(StubPlace.LatitudeDeg));
            ProceduralField field = ProceduralField.ForStub(stub, 32, 4096, 4000, 0x50345030u);
            ActivationTable table = ActivationTable.Build(CumulusPopulation.Standard, 0x7a1b1e5U, CumulusField.GroupCu, 800, 1);
            float spacing = CumulusPopulation.Standard.SpacingM(sheet);
            float lv = CoverUnion.DecorrelationLengthM(sheet);
            Sink.Info("p04b.cpu_setup_s", watch.Elapsed.TotalSeconds);
            Sink.Info("p04b.cu_spacing_m", spacing);
            Sink.Info("p04b.lv_m", lv);
            Debug.Log("WEATHERPLAYER stub I1 (" + StubI1.Label + "): " + StubPlace.ViewDataLine);

            RecordMap map125 = Map125(field.Maps);
            RecordMap mapL2 = Resample(map125, L2TexelM);

            watch.Restart();
            SiteLists lists = BuildLists(mapL2, table, spacing);
            double listS = watch.Elapsed.TotalSeconds;
            Sink.Info("p04b.b.cpu_build_s", listS);
            Sink.Info("p04b.b.cells", (double)lists.Nx * lists.Ny);
            Sink.Info("p04b.b.active_sites", lists.ActiveSites);
            Sink.Info("p04b.b.entries", lists.Entries.Length);
            Sink.Info("p04b.b.entries_per_active_site", lists.Entries.Length / Math.Max(1.0, lists.ActiveSites));
            Sink.Info("p04b.b.max_per_cell", lists.MaxPerCell);
            Sink.Info("p04b.b.bytes_heads", lists.Heads.Length * 4.0);
            Sink.Info("p04b.b.bytes_entries", lists.Entries.Length * 48.0);
            ListStats(lists, spacing);

            // (c) PCP over the orbit view's ground footprint (x -10 km +- 288 cells, y +- 160 cells; lattice-aligned).
            int px0 = (int)Math.Floor(-10000f / spacing) - 288, py0 = -160, pnx = 576, pny = 320;
            watch.Restart();
            List<float[]> pcpLevels = BakePcp(lists, px0, py0, pnx, pny, spacing, 8);
            Sink.Info("p04b.c.cpu_bake_s", watch.Elapsed.TotalSeconds);
            Sink.Info("p04b.c.cells_level0", pnx * pny);
            double pcpBytes = 0;
            foreach (float[] l in pcpLevels) pcpBytes += l.Length * 4.0;
            Sink.Info("p04b.c.bytes_rgba32f_all_levels", pcpBytes);
            float ia;
            float[] prof = Profile(out ia);
            Sink.Info("p04b.c.profile_integral", ia);
            OverlapPrecision();
            yield return Frames(1);

            var owned = new List<UnityEngine.Object>();
            var mat = new Material(shader);
            var q = new ComputeBuffer(table.Q.Length, 4);
            q.SetData(table.Q);
            mat.SetBuffer("_QTable", q);
            // The seed as the float with its 32 bits (the shader reads asuint); a float conversion would round it to a multiple of 128.
            float seedBits = BitConverter.ToSingle(BitConverter.GetBytes(StubI1.Seed), 0);
            mat.SetVector("_Sites", new Vector4(seedBits, 0f, spacing, ThetaDisp));
            Sink.Info("p04b.seed_float_rounding", (double)(uint)(float)StubI1.Seed - StubI1.Seed);
            mat.SetVector("_March", new Vector4(lv, 0f, 0f, 0f));
            var heads = new ComputeBuffer(lists.Heads.Length, 4);
            heads.SetData(lists.Heads);
            var entries = new ComputeBuffer(Math.Max(1, lists.Entries.Length), 48);
            entries.SetData(lists.Entries);
            mat.SetBuffer("_ListHeads", heads);
            mat.SetBuffer("_ListSites", entries);
            mat.SetVector("_ListGrid", new Vector4(lists.Gx0, lists.Gy0, lists.Nx, lists.Ny));
            var pcp = new Texture2D(pnx, pny, TextureFormat.RGBAFloat, true, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear };
            for (int k = 0; k < pcpLevels.Count; k++) pcp.SetPixelData(pcpLevels[k], k);
            pcp.Apply(false, true);
            owned.Add(pcp);
            mat.SetTexture("_Pcp", pcp);
            mat.SetVector("_PcpMap", new Vector4(px0 * spacing, py0 * spacing, 1f / (spacing * pnx), 1f / (spacing * pny)));
            mat.SetVector("_PcpLod", new Vector4(1f / spacing, pcpLevels.Count - 1, ia, -0.5f));
            var profTex = new Texture2D(prof.Length, 1, TextureFormat.RFloat, false, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            profTex.SetPixelData(prof, 0);
            profTex.Apply(false, true);
            owned.Add(profTex);
            mat.SetTexture("_Prof", profTex);
            Texture2D tex125 = Upload(map125, owned), texL2 = Upload(mapL2, owned);

            float tan30 = Mathf.Tan(30f * Mathf.Deg2Rad);
            var views = new[]
            {
                Make("near_cu", new Vector3(-10000f, 0f, 250f), new Vector3(1f, 0f, 0f), Vector3.forward, tan30, 150f, 350f, 20f, 2000f),
                Make("near_sc", new Vector3(10000f, 0f, 280f), new Vector3(1f, 0f, 0f), Vector3.forward, tan30, 150f, 350f, 20f, 2000f),
                Make("mid", new Vector3(0f, -10000f, 3000f), new Vector3(0f, 1f, -1f), Vector3.forward, tan30, 150f, 350f, 0f, 1e5f),
                Make("orbit_nadir", new Vector3(-10000f, 0f, 100000f), new Vector3(0f, 0f, -1f), Vector3.up, 9000f / 100000f * Height / Width, 150f, 350f, 0f, 1e6f),
            };

            // ------------------------------------------------------------ values: every candidate against REF (mapL2), and the PCP lod offset
            Bind(mat, mapL2, texL2);
            var vrt = new RenderTexture(Width, Height, 0, RenderTextureFormat.ARGBFloat) { name = "p04b values" };
            vrt.Create();
            var readback = new Texture2D(Width, Height, TextureFormat.RGBAFloat, false, true);
            foreach (View v in views)
            {
                SetView(mat, v);
                float[] refV = Values(mat, vrt, readback, 1);
                Sink.Info("p04b.values." + v.Name + ".ref.mean_T", Mean(refV, 0));
                Sink.Info("p04b.values." + v.Name + ".ref.mean_total", Mean(refV, 1));
                Sink.Info("p04b.values." + v.Name + ".ref.mean_cvol", Mean(refV, 3));
                int last = v.Name == "orbit_nadir" ? 6 : 5;
                for (int mode = 2; mode <= last; mode++)
                    Compare("p04b.values." + v.Name + "." + PassNames[mode], refV, Values(mat, vrt, readback, mode));
                if (v.Name == "orbit_nadir")
                {
                    foreach (float off in new[] { 0f, -0.25f, -1f })
                    {
                        mat.SetVector("_PcpLod", new Vector4(1f / spacing, pcpLevels.Count - 1, ia, off));
                        Compare("p04b.values." + v.Name + ".c_pcp_lodoff" + off.ToString("0.0"), refV, Values(mat, vrt, readback, 6));
                    }
                    mat.SetVector("_PcpLod", new Vector4(1f / spacing, pcpLevels.Count - 1, ia, -0.5f));
                }
                yield return Frames(1);
            }
            vrt.Release();

            // ------------------------------------------------------------ timing
            var rt = new RenderTexture(Width, Height, 0, RenderTextureFormat.ARGBHalf) { name = "p04b cost target" };
            rt.Create();
            var cmd = new CommandBuffer { name = "p04b site study cost" };
            Cam.AddCommandBuffer(CameraEvent.AfterEverything, cmd);
            var segments = new float[8];
            double queries = (double)Width * Height * Samples;
            // Run 2 (after run 1's seed / sampler fixes): mapL2 only; REF, (b), (b)+(e), (c). Run 1 timed map125 REF and (a), (a)+(e).
            foreach (int config in new[] { 1 })
            {
                RecordMap map = config == 0 ? map125 : mapL2;
                Bind(mat, map, config == 0 ? tex125 : texL2);
                foreach (View v in views)
                {
                    SetView(mat, v);
                    var passes = new List<int> { 0, 1 };
                    if (config == 1)
                    {
                        passes.AddRange(new[] { 4, 5 });
                        if (v.Name == "orbit_nadir") passes.Add(6);
                    }
                    double emptyMedian = double.NaN;
                    foreach (int pass in passes)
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
                        string key = "p04b." + map.Name + "." + v.Name + "." + PassNames[pass];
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
            }
            Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, cmd);
            rt.Release();
            q.Release();
            heads.Release();
            entries.Release();
            foreach (UnityEngine.Object o in owned) UnityEngine.Object.Destroy(o);
            Sink.Flag("cost_run_completed", true);
        }

        // ---------------------------------------------------------------- maps

        private static RecordMap Map125(FieldMaps m)
        {
            float[] src = m.KeyA[(int)Genus.Cu];
            var r = new RecordMap { Name = "map125", X0 = m.OriginXM, Y0 = m.OriginYM, Texel = m.TexelM, Nx = m.Nx, Ny = m.Ny, Rgba = new float[src.Length] };
            for (int i = 0; i < src.Length; i++) r.Rgba[i] = HalfPrecision.Round(src[i]);
            return r;
        }

        // The same field at a coarser texel over the same origin (values = the 125 m map's bilinear value at the texel centre, half-rounded).
        private static RecordMap Resample(RecordMap src, float texel)
        {
            int nx = (int)Math.Ceiling(src.Nx * src.Texel / texel), ny = (int)Math.Ceiling(src.Ny * src.Texel / texel);
            var r = new RecordMap { Name = "mapL2", X0 = src.X0, Y0 = src.Y0, Texel = texel, Nx = nx, Ny = ny, Rgba = new float[nx * ny * 4] };
            var o = new float[4];
            for (int j = 0; j < ny; j++)
            for (int i = 0; i < nx; i++)
            {
                src.Bilinear(src.X0 + (i + 0.5f) * texel, src.Y0 + (j + 0.5f) * texel, o);
                for (int c = 0; c < 4; c++) r.Rgba[(j * nx + i) * 4 + c] = HalfPrecision.Round(o[c]);
            }
            return r;
        }

        private static Texture2D Upload(RecordMap m, List<UnityEngine.Object> owned)
        {
            var bytes = new byte[m.Rgba.Length * 2];
            for (int i = 0; i < m.Rgba.Length; i++)
            {
                ushort h = HalfPrecision.ToBits(m.Rgba[i]);
                bytes[2 * i] = (byte)(h & 0xff);
                bytes[2 * i + 1] = (byte)(h >> 8);
            }
            var tex = new Texture2D(m.Nx, m.Ny, TextureFormat.RGBAHalf, false, true) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
            tex.LoadRawTextureData(bytes);
            tex.Apply(false, false);
            owned.Add(tex);
            return tex;
        }

        private static void Bind(Material mat, RecordMap m, Texture2D tex)
        {
            mat.SetTexture("_StudyRec", tex);
            mat.SetVector("_StudyRecMap", new Vector4(m.X0, m.Y0, 1f / m.Texel, m.Texel));
            mat.SetVector("_StudyRecSize", new Vector4(m.Nx, m.Ny, 1f / (m.Texel * m.Nx), 1f / (m.Texel * m.Ny)));
        }

        private static void SetView(Material mat, View v)
        {
            mat.SetVector("_CamPos", v.Pos);
            mat.SetVector("_CamRight", new Vector4(v.Right.x, v.Right.y, v.Right.z, v.TanX));
            mat.SetVector("_CamUp", new Vector4(v.Up.x, v.Up.y, v.Up.z, v.TanY));
            mat.SetVector("_CamFwd", v.Fwd);
            mat.SetVector("_Shell", new Vector4(v.ShellLo, v.ShellHi, v.TNear, v.TFar));
        }

        // ---------------------------------------------------------------- (b) lists, built on the CPU (twin of the GPU head and build)

        private static uint Mix(uint x)
        {
            return SiteHash.Mix(x);
        }

        private static float U(uint key, uint k)
        {
            return SiteHash.Uniform(key, k);
        }

        private static SiteLists BuildLists(RecordMap map, ActivationTable table, float a)
        {
            var l = new SiteLists
            {
                Gx0 = (int)Math.Floor(map.X0 / a),
                Gy0 = (int)Math.Floor(map.Y0 / a),
            };
            l.Nx = (int)Math.Floor((map.X0 + map.Nx * map.Texel) / a) - l.Gx0 + 1;
            l.Ny = (int)Math.Floor((map.Y0 + map.Ny * map.Texel) / a) - l.Gy0 + 1;
            l.PerCell = new List<StudySite>[l.Nx * l.Ny];
            var rec = new float[4];
            uint pre = Mix(Mix(Mix(StubI1.Seed) ^ CumulusField.GroupCu) ^ 0u);
            double lnS0 = Math.Log(CumulusPopulation.SizeMin), lnS1 = Math.Log(CumulusPopulation.SizeMax);
            double lnA0 = Math.Log(CumulusPopulation.AspectMin), lnA1 = Math.Log(CumulusPopulation.AspectMax);
            for (int ly = 0; ly < l.Ny; ly++)
            for (int lx = 0; lx < l.Nx; lx++)
            {
                int ix = l.Gx0 + lx, iy = l.Gy0 + ly;
                uint key = Mix(Mix(pre ^ unchecked((uint)ix)) ^ unchecked((uint)iy));
                float cx = ((float)ix + U(key, 0)) * a, cy = ((float)iy + U(key, 1)) * a;
                float rank = U(key, 5);
                map.Bilinear(cx, cy, rec);
                if (!(rec[0] > 0f) || !(rank < table.Probability(rec[0])))
                    continue;
                float size = (float)Math.Exp(lnS0 + U(key, 2) * (lnS1 - lnS0));
                float aspect = (float)Math.Exp(lnA0 + U(key, 3) * (lnA1 - lnA0));
                float theta = (float)Math.PI * U(key, 4);
                float r = 0.5f / CumulusPopulation.SpacingPerDiameter * size * a;
                float sa = (float)Math.Sqrt(aspect);
                float major = r * sa, minor = r / sa;
                float depth = (rec[2] - rec[1]) * size / CumulusPopulation.SizeMax;
                float c = (float)Math.Cos(theta), s = (float)Math.Sin(theta);
                float ex = (float)Math.Sqrt(major * c * (major * c) + minor * s * (minor * s)) * 1.0001f + 1e-3f;
                float ey = (float)Math.Sqrt(major * s * (major * s) + minor * c * (minor * c)) * 1.0001f + 1e-3f;
                var site = new StudySite
                {
                    X = cx, Y = cy, Cos = c, Sin = s, Major = major, Minor = minor, Base = rec[1], Top = rec[1] + depth, Kappa = rec[3],
                    Sx0 = (int)Math.Floor((cx - ex) / a), Sy0 = (int)Math.Floor((cy - ey) / a),
                };
                int sx1 = (int)Math.Floor((cx + ex) / a), sy1 = (int)Math.Floor((cy + ey) / a);
                l.ActiveSites++;
                for (int jy = Math.Max(site.Sy0, l.Gy0); jy <= Math.Min(sy1, l.Gy0 + l.Ny - 1); jy++)
                for (int jx = Math.Max(site.Sx0, l.Gx0); jx <= Math.Min(sx1, l.Gx0 + l.Nx - 1); jx++)
                {
                    int t = (jy - l.Gy0) * l.Nx + (jx - l.Gx0);
                    if (l.PerCell[t] == null) l.PerCell[t] = new List<StudySite>(2);
                    l.PerCell[t].Add(site);
                }
            }
            l.Heads = new uint[l.Nx * l.Ny];
            int total = 0;
            for (int t = 0; t < l.PerCell.Length; t++)
                if (l.PerCell[t] != null) total += l.PerCell[t].Count;
            l.Entries = new StudySite[total];
            int off = 0;
            for (int t = 0; t < l.PerCell.Length; t++)
            {
                int n = l.PerCell[t] == null ? 0 : l.PerCell[t].Count;
                if (n > 255) throw new InvalidOperationException("more than 255 sites in one cell list");
                l.MaxPerCell = Math.Max(l.MaxPerCell, n);
                l.Heads[t] = ((uint)off << 8) | (uint)n;
                for (int k = 0; k < n; k++) l.Entries[off + k] = l.PerCell[t][k];
                off += n;
            }
            return l;
        }

        // Mean list length in the Cu patch interior (x -18..-2 km) and its share of empty cells.
        private void ListStats(SiteLists l, float a)
        {
            long cells = 0, entries = 0, empty = 0;
            for (int ly = 0; ly < l.Ny; ly++)
            for (int lx = 0; lx < l.Nx; lx++)
            {
                float x = (l.Gx0 + lx + 0.5f) * a, y = (l.Gy0 + ly + 0.5f) * a;
                if (x < -18000f || x > -2000f || Math.Abs(y) > 8000f) continue;
                int n = l.PerCell[ly * l.Nx + lx] == null ? 0 : l.PerCell[ly * l.Nx + lx].Count;
                cells++;
                entries += n;
                if (n == 0) empty++;
            }
            Sink.Info("p04b.b.cu_interior_entries_per_cell", entries / (double)Math.Max(1, cells));
            Sink.Info("p04b.b.cu_interior_empty_cell_share", empty / (double)Math.Max(1, cells));
        }

        // ---------------------------------------------------------------- (c) PCP bake (CPU; the same sites, P03's closed forms)

        private static CumulusSite ToSite(StudySite s)
        {
            float theta = (float)Math.Atan2(s.Sin, s.Cos);
            return CumulusSiteKernel.Make(s.X, s.Y, theta, s.Major, s.Minor, s.Base, s.Top, s.Kappa, 0f, true);
        }

        // Level 0: per lattice cell c_col = 1 - prod(1 - projected footprint cover of the cell box) (P3-v4 2.3's union), m1 / m2 = mean of the
        // column optical depth / its square over g x g point columns (union of nested columns taken as the longest). Parents = means of the
        // children (exact region sums for m1, m2; c_col as the area mean).
        private static List<float[]> BakePcp(SiteLists lists, int px0, int py0, int nx, int ny, float a, int g)
        {
            var level0 = new float[nx * ny * 4];
            var sites = new List<CumulusSite>(8);
            for (int j = 0; j < ny; j++)
            for (int i = 0; i < nx; i++)
            {
                int lx = px0 + i - lists.Gx0, ly = py0 + j - lists.Gy0;
                sites.Clear();
                if (lx >= 0 && ly >= 0 && lx < lists.Nx && ly < lists.Ny && lists.PerCell[ly * lists.Nx + lx] != null)
                    foreach (StudySite s in lists.PerCell[ly * lists.Nx + lx]) sites.Add(ToSite(s));
                float cx = (px0 + i + 0.5f) * a, cy = (py0 + j + 0.5f) * a;
                float clear = 1f;
                foreach (CumulusSite s in sites) clear *= 1f - CumulusSiteKernel.ProjectedFootprintCover(s, cx, cy, a);
                double m1 = 0, m2 = 0;
                if (sites.Count > 0)
                {
                    for (int v = 0; v < g; v++)
                    for (int u = 0; u < g; u++)
                    {
                        float x = (px0 + i + (u + 0.5f) / g) * a, y = (py0 + j + (v + 0.5f) / g) * a;
                        float tau = 0f;
                        foreach (CumulusSite s in sites) tau = Math.Max(tau, CumulusSiteKernel.ColumnDepth(s, x, y, 0f));
                        m1 += tau;
                        m2 += tau * tau;
                    }
                    m1 /= g * g;
                    m2 /= g * g;
                }
                int t = (j * nx + i) * 4;
                level0[t] = 1f - clear;
                level0[t + 1] = (float)m1;
                level0[t + 2] = (float)m2;
                level0[t + 3] = 0f;
            }
            var levels = new List<float[]> { level0 };
            int w = nx, h = ny;
            while (w > 1 || h > 1)
            {
                int pw = Math.Max(1, w / 2), ph = Math.Max(1, h / 2);
                float[] src = levels[levels.Count - 1], dst = new float[pw * ph * 4];
                for (int j = 0; j < ph; j++)
                for (int i = 0; i < pw; i++)
                {
                    int n = 0;
                    for (int dj = 0; dj < 2; dj++)
                    for (int di = 0; di < 2; di++)
                    {
                        int si = 2 * i + di, sj = 2 * j + dj;
                        if (si >= w || sj >= h) continue;
                        n++;
                        for (int c = 0; c < 4; c++) dst[(j * pw + i) * 4 + c] += src[(sj * w + si) * 4 + c];
                    }
                    for (int c = 0; c < 4; c++) dst[(j * pw + i) * 4 + c] /= n;
                }
                levels.Add(dst);
                w = pw;
                h = ph;
            }
            return levels;
        }

        // Size-averaged cross-section area of the site kernel over z_rel = (z - base) / layer depth in [-0.5, 1] (96 nodes), / its maximum;
        // integral over [0, 1] returned (the vertical rule's normalisation). Sizes log-uniform [0.5, 2], depth_s = depth x s / 2, widest at
        // 0.25 depth_s above the base, vertical semi-axis 0.75 depth_s, area ~ s^2 (CumulusSiteKernel / CumulusPopulation).
        private static float[] Profile(out float integral)
        {
            const int n = 96, ns = 4000;
            var a = new float[n];
            float max = 0f;
            for (int i = 0; i < n; i++)
            {
                double z = -0.5 + 1.5 * i / (n - 1), sum = 0;
                for (int k = 0; k < ns; k++)
                {
                    double s = Math.Exp(Math.Log(0.5) + (k + 0.5) / ns * Math.Log(4.0)), d = 0.5 * s;
                    if (z > d) continue;
                    double t = (z - 0.25 * d) / (0.75 * d), qv = 1 - t * t;
                    if (qv > 0) sum += s * s * qv;
                }
                a[i] = (float)(sum / ns);
                max = Math.Max(max, a[i]);
            }
            double integ = 0;
            int cnt = 0;
            for (int i = 0; i < n; i++)
            {
                a[i] /= max;
                double z = -0.5 + 1.5 * i / (n - 1);
                if (z >= 0) { integ += a[i]; cnt++; }
            }
            integral = (float)(integ / Math.Max(1, cnt));
            return a;
        }

        // ---------------------------------------------------------------- (e) check: P03's float closed form against the same in double

        // Random boxes of side 0.01-20 m (log-uniform) whose centre lies within +-10 % of an ellipse's boundary (semi-axes 10-50 m): the
        // float closed form (CumulusSiteKernel.EllipseBoxCover, the HLSL's twin) and the fast paths of (e), each against the double form.
        private void OverlapPrecision()
        {
            var rng = new System.Random(7);
            var refMax = new double[3];
            var fastMax = new double[3];
            var fired = new int[3];
            var count = new int[3];
            for (int i = 0; i < 300000; i++)
            {
                double a = 10 + 40 * rng.NextDouble(), b = 10 + 40 * rng.NextDouble(), th = Math.PI * rng.NextDouble();
                double wF = Math.Exp(Math.Log(0.01) + rng.NextDouble() * Math.Log(2000.0));
                double phi = 2 * Math.PI * rng.NextDouble(), rho = 1 + 0.2 * (rng.NextDouble() - 0.5);
                double u = a * rho * Math.Cos(phi), v = b * rho * Math.Sin(phi);
                double c = Math.Cos(th), s = Math.Sin(th);
                double dx = u * c - v * s, dy = u * s + v * c;
                double exact = BoxCoverDouble(dx, dy, c, s, a, b, wF);
                float f = CumulusSiteKernel.EllipseBoxCover((float)dx, (float)dy, (float)c, (float)s, (float)a, (float)b, (float)wF);
                int bucket = wF < 0.1 ? 0 : (wF < 1.0 ? 1 : 2);
                count[bucket]++;
                refMax[bucket] = Math.Max(refMax[bucket], Math.Abs(f - exact));
                double mu = (dx * c + dy * s) / a, mv = (-dx * s + dy * c) / b;
                double len = Math.Sqrt(mu * mu + mv * mv), r = 0.70710678 * wF / Math.Min(a, b);
                if (len >= 1 + r || len + r <= 1)
                {
                    fired[bucket]++;
                    fastMax[bucket] = Math.Max(fastMax[bucket], Math.Abs((len >= 1 + r ? 0.0 : 1.0) - exact));
                }
            }
            string[] names = { "w_lt_0.1m", "w_0.1_1m", "w_ge_1m" };
            for (int k = 0; k < 3; k++)
            {
                Sink.Info("p04b.e.cases_" + names[k], count[k]);
                Sink.Info("p04b.e.ref_float_max_err_" + names[k], refMax[k]);
                Sink.Info("p04b.e.fast_fired_share_" + names[k], fired[k] / (double)Math.Max(1, count[k]));
                Sink.Info("p04b.e.fast_max_err_" + names[k], fastMax[k]);
            }
        }

        private static double BoxCoverDouble(double dx, double dy, double c, double sn, double a, double b, double wF)
        {
            double h = 0.5 * wF;
            double[] px = { dx - h, dx + h, dx + h, dx - h }, py = { dy - h, dy - h, dy + h, dy + h };
            var mu = new double[4];
            var mv = new double[4];
            for (int k = 0; k < 4; k++)
            {
                mu[k] = (px[k] * c + py[k] * sn) / a;
                mv[k] = (-px[k] * sn + py[k] * c) / b;
            }
            double area = 0;
            for (int k = 0; k < 4; k++) area += DiscTriangleDouble(mu[k], mv[k], mu[(k + 1) % 4], mv[(k + 1) % 4]);
            double f = area * a * b / (wF * wF);
            return f < 0 ? 0 : (f > 1 ? 1 : f);
        }

        private static double DiscTriangleDouble(double px, double py, double qx, double qy)
        {
            double dx = qx - px, dy = qy - py, a2 = dx * dx + dy * dy;
            if (a2 <= 1e-300) return 0;
            double b2 = px * dx + py * dy, c2 = px * px + py * py - 1, disc = b2 * b2 - a2 * c2;
            Func<double, double, double, double, double> sector = (ux, uy, vx, vy) => 0.5 * Math.Atan2(ux * vy - uy * vx, ux * vx + uy * vy);
            if (disc <= 0) return sector(px, py, qx, qy);
            double sq = Math.Sqrt(disc), t1 = Math.Min(1, Math.Max(0, (-b2 - sq) / a2)), t2 = Math.Min(1, Math.Max(0, (-b2 + sq) / a2));
            double r1x = px + t1 * dx, r1y = py + t1 * dy, r2x = px + t2 * dx, r2y = py + t2 * dy;
            return sector(px, py, r1x, r1y) + 0.5 * (r1x * r2y - r1y * r2x) + sector(r2x, r2y, qx, qy);
        }

        // ---------------------------------------------------------------- values and comparison

        private static float[] Values(Material mat, RenderTexture vrt, Texture2D readback, int mode)
        {
            mat.SetFloat("_Mode", mode);
            Graphics.Blit(null, vrt, mat, ValuePass);
            RenderTexture.active = vrt;
            readback.ReadPixels(new Rect(0, 0, Width, Height), 0, 0);
            readback.Apply();
            RenderTexture.active = null;
            Color[] px = readback.GetPixels();
            var v = new float[px.Length * 4];
            for (int i = 0; i < px.Length; i++)
            {
                v[4 * i] = px[i].r;
                v[4 * i + 1] = px[i].g;
                v[4 * i + 2] = px[i].b;
                v[4 * i + 3] = px[i].a;
            }
            return v;
        }

        private static double Mean(float[] v, int c)
        {
            double s = 0;
            for (int i = c; i < v.Length; i += 4) s += v[i];
            return s / (v.Length / 4);
        }

        // Per channel (0 T, 1 column total, 2 max c_vol, 3 mean c_vol): max and mean abs difference, p99 of |dT|, pixels |dT| > 1e-3; image
        // mean of (1 - T) and of the column total relative to REF; worst 64 x 64 block of (1 - T) relative; 16 x 16 window std ratio of T.
        private void Compare(string key, float[] r, float[] c)
        {
            int n = r.Length / 4;
            var dT = new float[n];
            int over = 0;
            for (int ch = 0; ch < 4; ch++)
            {
                double mx = 0, sum = 0;
                for (int i = 0; i < n; i++)
                {
                    double d = Math.Abs(c[4 * i + ch] - r[4 * i + ch]);
                    if (double.IsNaN(d)) d = 1e9;
                    mx = Math.Max(mx, d);
                    sum += d;
                    if (ch == 0)
                    {
                        dT[i] = (float)d;
                        if (d > 1e-3) over++;
                    }
                }
                string[] names = { "T", "total", "cmax", "cmean" };
                Sink.Info(key + ".max_abs_" + names[ch], mx);
                Sink.Info(key + ".mean_abs_" + names[ch], sum / n);
            }
            Array.Sort(dT);
            Sink.Info(key + ".p99_abs_T", dT[(int)(0.99 * (n - 1))]);
            Sink.Info(key + ".pixels_dT_over_1e-3", over);
            double rc = 0, cc = 0, rt = 0, ct = 0;
            for (int i = 0; i < n; i++)
            {
                rc += 1 - r[4 * i];
                cc += 1 - c[4 * i];
                rt += r[4 * i + 1];
                ct += c[4 * i + 1];
            }
            Sink.Info(key + ".image_cover_rel", rc > 0 ? (cc - rc) / rc : 0);
            Sink.Info(key + ".image_total_rel", rt > 0 ? (ct - rt) / rt : 0);
            double worst = 0;
            for (int by = 0; by + 64 <= Height; by += 64)
            for (int bx = 0; bx + 64 <= Width; bx += 64)
            {
                double a = 0, b = 0;
                for (int y = by; y < by + 64; y++)
                for (int x = bx; x < bx + 64; x++)
                {
                    a += 1 - r[4 * (y * Width + x)];
                    b += 1 - c[4 * (y * Width + x)];
                }
                if (a > 64 * 64 * 0.01) worst = Math.Max(worst, Math.Abs(b - a) / a);
            }
            Sink.Info(key + ".worst_block64_cover_rel", worst);
            double ratioSum = 0;
            int windows = 0, outside = 0;
            for (int by = 0; by + 16 <= Height; by += 16)
            for (int bx = 0; bx + 16 <= Width; bx += 16)
            {
                double ra = 0, ra2 = 0, ca = 0, ca2 = 0;
                for (int y = by; y < by + 16; y++)
                for (int x = bx; x < bx + 16; x++)
                {
                    double tr = r[4 * (y * Width + x)], tc = c[4 * (y * Width + x)];
                    ra += tr; ra2 += tr * tr; ca += tc; ca2 += tc * tc;
                }
                double sr = Math.Sqrt(Math.Max(0, ra2 / 256 - (ra / 256) * (ra / 256))), sc = Math.Sqrt(Math.Max(0, ca2 / 256 - (ca / 256) * (ca / 256)));
                if (sr < 0.02) continue;
                double q = sc / sr;
                ratioSum += q;
                windows++;
                if (q < 0.9 || q > 1.1) outside++;
            }
            Sink.Info(key + ".window16_std_ratio_mean", windows > 0 ? ratioSum / windows : double.NaN);
            Sink.Info(key + ".window16_outside_0.9_1.1_share", windows > 0 ? outside / (double)windows : double.NaN);
            Sink.Info(key + ".window16_count", windows);
        }
    }
}
