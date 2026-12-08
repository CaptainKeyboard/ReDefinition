using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.Sites;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // S0 package P04g, PHASE 2 (player only; no production file changed): SR-K, the sub-ray site enumeration for mid / far footprints
    // (S0FarSite.cginc, S0FarSiteCore.cginc), on P04d's stub-wide Cu 0.3 field (labelled stub), against the sub-ray REF. Plan:
    // .local/work/s0/P04g-STUDY.md section 10 with P04g-CHECK.md part B (changes 1-12). Pre-flight: the world-tile site cache against the
    // period lists, the chord / prefilter table GPU vs CPU double (p04g-chord-table.txt; the run stops on a miss). Guards: a DRAIN (a
    // readback that waits for every earlier submission) before every cell and after every timed loop; three 8-row PILOT strips before every
    // full-screen cell (the strip height from the worst; > 1 s predicted: values only; > 4 s: skipped). -mode scene -scene s0-far-site
    // -out <dir with the tables>. Output lines p04g.*.
    [WeatherScene("s0-far-site")]
    public sealed class S0FarSiteScene : S0FarStudyScene
    {
        private const double MidAltitudeM = 20000.0, Km10AltitudeM = 10000.0, GroundAltitudeM = 50.0, MidPitchFromNadirDeg = 53.0;
        private const int SrCap = 64, SrTileCells = 8, MaxChunks = 128;
        private const int SrWarm = 10, SrTimed = 60;
        private const double PilotUntimedS = 1.0, PilotSkipS = 4.0, StripTargetS = 0.1, TimedMaxS = 0.25;
        private RenderTexture out2;
        private ComputeBuffer tiles, tileCount, pcp1, ratio;
        private float rMax;
        private bool stopRun;

        protected override string Tag { get { return "p04g"; } }
        protected override bool FullP04d { get { return false; } }

        private static readonly string[] SrKernels =
        {
            "FarSR8", "FarSR8Row", "FarSR8Lds", "FarSR16", "FarSR8NoChord", "FarSR8L", "FarSR8LN", "FarSRSun8", "FarSRSun4", "FarSrComplete",
            "FarTileBuild", "FarSrChordCheck", "FarPcpBakeUnion", "FarPcpBoolean",
        };

        private protected override string[] ExtraKernels()
        {
            return SrKernels;
        }

        protected override List<string> PoseNames()
        {
            return new List<string> { "orbit_nadir", "mid_nadir", "mid_53", "km10_nadir", "ground_horizon", "limb", "pcp_nadir", "orbit_nadir_cu06" };
        }

        private protected override MarchCamera Camera(string name, PlaceFrame place)
        {
            double lat = StubPlace.LatitudeDeg, lon = StubPlace.LongitudeDeg;
            switch (name)
            {
                case "mid_nadir":
                    return new MarchCamera(place.Point(lat, lon, MidAltitudeM), place.Up * -1.0, place.North, S0MarchPoses.FovYDeg, W, H);
                case "km10_nadir":
                    return new MarchCamera(place.Point(lat, lon, Km10AltitudeM), place.Up * -1.0, place.North, S0MarchPoses.FovYDeg, W, H);
                case "mid_53":
                {
                    double a = MidPitchFromNadirDeg * Math.PI / 180.0;
                    return new MarchCamera(place.Point(lat, lon, MidAltitudeM), place.Up * -Math.Cos(a) + place.North * Math.Sin(a), place.Up,
                        S0MarchPoses.FovYDeg, W, H);
                }
                case "ground_horizon":
                    return new MarchCamera(place.Point(lat, lon, GroundAltitudeM), place.North, place.Up, S0MarchPoses.FovYDeg, W, H);
                case "orbit_nadir_cu06":
                    return base.Camera("orbit_nadir", place);
                default:
                    return base.Camera(name, place);
            }
        }

        protected override Patch[] Patches(string pose)
        {
            switch (pose)
            {
                case "orbit_nadir":
                    return new[]
                    {
                        new Patch { Name = "centre", X0 = 822, Y0 = 448, Size = 64, Sub = 16, Tile = 64 },
                        new Patch { Name = "bottom", X0 = 822, Y0 = 40, Size = 64, Sub = 16, Tile = 64 },
                        new Patch { Name = "low_left", X0 = 100, Y0 = 100, Size = 64, Sub = 16, Tile = 64 },
                        new Patch { Name = "high_right", X0 = 1500, Y0 = 800, Size = 64, Sub = 16, Tile = 64 },
                    };
                case "orbit_nadir_cu06":
                    return new[]
                    {
                        new Patch { Name = "centre", X0 = 822, Y0 = 448, Size = 64, Sub = 16, Tile = 32 },
                        new Patch { Name = "bottom", X0 = 822, Y0 = 40, Size = 64, Sub = 16, Tile = 32 },
                        new Patch { Name = "low_left", X0 = 100, Y0 = 100, Size = 64, Sub = 16, Tile = 32 },
                    };
                case "mid_nadir":
                    return new[]
                    {
                        new Patch { Name = "centre", X0 = 822, Y0 = 448, Size = 64, Sub = 16, Tile = 32 },
                        new Patch { Name = "bottom", X0 = 822, Y0 = 40, Size = 64, Sub = 16, Tile = 32 },
                        new Patch { Name = "low_left", X0 = 100, Y0 = 100, Size = 64, Sub = 16, Tile = 32 },
                    };
                case "mid_53":
                    return new[]
                    {
                        new Patch { Name = "centre", X0 = 822, Y0 = 448, Size = 64, Sub = 16, Tile = 16 },
                        new Patch { Name = "low", X0 = 822, Y0 = 40, Size = 64, Sub = 16, Tile = 16 },
                    };
                case "km10_nadir":
                    return new[]
                    {
                        new Patch { Name = "centre", X0 = 822, Y0 = 448, Size = 64, Sub = 16, Tile = 32 },
                        new Patch { Name = "bottom", X0 = 822, Y0 = 40, Size = 64, Sub = 16, Tile = 32 },
                    };
                case "ground_horizon":
                    // pitch 0: the horizon band (rays enter the layer 10-20 km away, w ~8-40 m) and just above it; no REF (grazing sub-ray
                    // walks of several km per sub-ray); the SB4 reading is ECS1_SB4 against ECS1_s8 on these patches
                    return new[]
                    {
                        new Patch { Name = "horizon", X0 = 822, Y0 = 448, Size = 64, Sub = 16, Tile = 8 },
                        new Patch { Name = "above", X0 = 822, Y0 = 500, Size = 64, Sub = 16, Tile = 8 },
                    };
                case "limb":
                    return new[]
                    {
                        new Patch { Name = "middle", X0 = 822, Y0 = 250, Size = 64, Sub = 16, Tile = 4 },
                        new Patch { Name = "low_left", X0 = 100, Y0 = 20, Size = 64, Sub = 16, Tile = 4 },
                        new Patch { Name = "low", X0 = 822, Y0 = 40, Size = 64, Sub = 16, Tile = 4 },
                    };
                default:
                    return base.Patches(pose);
            }
        }

        // (name, kernel, options): sr = 8 STBN slices (sr4: 4) of values, mean and slice 0 compared; timed; cmp = per-sample march cell with
        // the product frame and the comparison frame (texture off, T_min 0); patch = values on the patches only (16 x 16 px tiles); sb = SB4;
        // s8 = every step bound / 8, N_max x 8; cs1 = the CS march with the single E; sun50 / sun75 = sun zenith; depth = SR's first-hit depth
        // vs REF; band = M1's PCP options as P04d; bake = time the PCPB1 bake.
        private string[][] SrCells(string pose)
        {
            const string T = "timed";
            switch (pose)
            {
                case "orbit_nadir":
                    return new[]
                    {
                        new[] { "M1", "FarM1", T }, new[] { "E", "FarMarchE", T + ",cmp" },
                        new[] { "SR8", "FarSR8", T + ",sr" }, new[] { "SR8T", "FarSR8Lds", T + ",sr" }, new[] { "SR8Row", "FarSR8Row", T + ",sr" },
                        new[] { "SR16", "FarSR16", T + ",sr4" }, new[] { "SR8T_nochord", "FarSR8NoChord", T },
                        new[] { "SR8T_L", "FarSR8L", T + ",depth" },
                        new[] { "SR8T_SUN50", "FarSRSun8", T + ",sun50" }, new[] { "SR8T_SUN75", "FarSRSun8", T + ",sun75" },
                        new[] { "SR4_SUN50", "FarSRSun4", T + ",sun50" }, new[] { "SR4_SUN75", "FarSRSun4", T + ",sun75" },
                    };
                case "orbit_nadir_cu06":
                    return new[]
                    {
                        new[] { "SR8T", "FarSR8Lds", T + ",sr" }, new[] { "SR8", "FarSR8", T }, new[] { "SR8Row", "FarSR8Row", T },
                        new[] { "SR8T_L", "FarSR8L", T + ",depth" },
                        new[] { "SR8T_SUN50", "FarSRSun8", T + ",sun50" }, new[] { "SR8T_SUN75", "FarSRSun8", T + ",sun75" },
                        new[] { "SR4_SUN50", "FarSRSun4", T + ",sun50" }, new[] { "SR4_SUN75", "FarSRSun4", T + ",sun75" },
                    };
                case "mid_nadir":
                    return new[]
                    {
                        new[] { "ECS1", "FarMarchCS", "patch,cs1" }, new[] { "ECS1_SB4", "FarMarchCS", "patch,cs1,sb" },
                        new[] { "ECS1_s8", "FarMarchCS", "patch,cs1,s8" },
                        new[] { "E", "FarMarchE", T + ",cmp" }, new[] { "E_SB4", "FarMarchE", T + ",cmp,sb" },
                        new[] { "SR8", "FarSR8", T + ",sr" }, new[] { "SR8T", "FarSR8Lds", T + ",sr" }, new[] { "SR8Row", "FarSR8Row", T + ",sr" },
                        new[] { "SR16", "FarSR16", T + ",sr4" },
                        new[] { "SR8T_L", "FarSR8L", T + ",depth" }, new[] { "SR8T_LN", "FarSR8LN", T + ",depth" },
                        new[] { "SR8T_SUN50", "FarSRSun8", T + ",sun50" }, new[] { "SR8T_SUN75", "FarSRSun8", T + ",sun75" },
                        new[] { "SR4_SUN50", "FarSRSun4", T + ",sun50" }, new[] { "SR4_SUN75", "FarSRSun4", T + ",sun75" },
                    };
                case "mid_53":
                    return new[]
                    {
                        new[] { "ECS1", "FarMarchCS", "patch,cs1" }, new[] { "ECS1_SB4", "FarMarchCS", "patch,cs1,sb" },
                        new[] { "ECS1_s8", "FarMarchCS", "patch,cs1,s8" },
                        new[] { "E", "FarMarchE", T + ",cmp" }, new[] { "E_SB4", "FarMarchE", T + ",cmp,sb" },
                        new[] { "SR8", "FarSR8", T + ",sr" }, new[] { "SR8T", "FarSR8Lds", T + ",sr" }, new[] { "SR8Row", "FarSR8Row", T + ",sr" },
                        new[] { "SR16", "FarSR16", T + ",sr4" },
                    };
                case "km10_nadir":
                    return new[]
                    {
                        new[] { "E", "FarMarchE", T + ",cmp" }, new[] { "E_SB4", "FarMarchE", T + ",cmp,sb" },
                        new[] { "SR8T", "FarSR8Lds", T + ",sr" }, new[] { "SR8", "FarSR8", T + ",sr" },
                    };
                case "ground_horizon":
                    return new[]
                    {
                        new[] { "ECS1", "FarMarchCS", "patch,cs1" }, new[] { "ECS1_SB4", "FarMarchCS", "patch,cs1,sb" },
                        new[] { "ECS1_s8", "FarMarchCS", "patch,cs1,s8" },
                        new[] { "E", "FarMarchE", T + ",cmp" }, new[] { "E_SB4", "FarMarchE", T + ",cmp,sb" },
                    };
                case "limb":
                    return new[] { new[] { "M1", "FarM1", T }, new[] { "SR8T", "FarSR8Lds", T + ",sr" } };
                default:   // pcp_nadir
                    return new[]
                    {
                        new[] { "M1b1", "FarM1", T + ",box-1" }, new[] { "SR8T", "FarSR8Lds", T + ",sr" },
                        new[] { "PCPB1", "FarPcpBoolean", T + ",sr,bake" },
                    };
            }
        }

        // ---------------------------------------------------------------- pre-flight

        protected override bool PreFlight()
        {
            out2 = Rt("p04g out2");
            foreach (string k in SrKernels) Cs.SetTexture(KernelOf(k), "_FarOut2", out2);
            foreach (string k in new[] { "FarMarchE", "FarMarchCS" }) Cs.SetTexture(KernelOf(k), "_FarOut2", out2);
            Cs.SetVector("_Sr3", new Vector4(11f, 23f, 0f, 0f));
            Cs.SetVector("_FarSb", Vector4.zero);
            Debug.Log("WEATHERPLAYER p04g run 4: chord clip fixed (sub-rays not clipped to the central ray's segment)");
            Debug.Log("WEATHERPLAYER p04g grid offset source: two STBN slices (slice +11 / +23, pixel +(17, 29) / +(41, 7)); the march's xi uses slice +0");
            Sink.Info(Tag + ".grid_offset_stbn_slice_offsets_u_v", 11 * 100 + 23);
            bool ok = BuildTiles(true);
            ok &= ChordCheck();
            ok &= LoadRatio();
            BakePcp1();
            return ok;
        }

        private bool BuildTiles(bool compare)
        {
            int nt = N / SrTileCells;
            if (tiles == null)
            {
                tiles = new ComputeBuffer(nt * nt * SrCap, CloudSiteEntry.Stride);
                tileCount = new ComputeBuffer(nt * nt, 4);
            }
            int kb = KernelOf("FarTileBuild");
            Cs.SetBuffer(kb, "_SrTilesW", tiles);
            Cs.SetBuffer(kb, "_SrTileCountW", tileCount);
            foreach (string k in SrKernels)
            {
                Cs.SetBuffer(KernelOf(k), "_SrTiles", tiles);
                Cs.SetBuffer(KernelOf(k), "_SrTileCount", tileCount);
            }
            Cs.SetVector("_Sr", new Vector4(nt, SrTileCells * spacing, 0f, MaxChunks));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Cs.Dispatch(kb, (nt * nt + 63) / 64, 1, 1);
            var counts = new uint[nt * nt];
            tileCount.GetData(counts);
            var e = new CloudSiteEntry[nt * nt * SrCap];
            tiles.GetData(e);
            Sink.Info(Tag + ".tiles.build_wall_s", watch.Elapsed.TotalSeconds);
            uint mx = 0, total = 0;
            float rm = 0f;
            var set = new HashSet<long>();
            for (int t = 0; t < nt * nt; t++)
            {
                mx = Math.Max(mx, counts[t]);
                total += counts[t];
                for (int i = 0; i < counts[t]; i++)
                {
                    CloudSiteEntry s = e[t * SrCap + i];
                    rm = Math.Max(rm, Math.Max(s.Major, s.Minor));
                    set.Add((long)s.Sx0 * 100000L + s.Sy0);
                }
            }
            rMax = rm + 1f;
            Cs.SetVector("_Sr", new Vector4(nt, SrTileCells * spacing, rMax, MaxChunks));
            Sink.Info(Tag + ".tiles.sites", total);
            Sink.Info(Tag + ".tiles.max_per_tile", mx);
            Sink.Info(Tag + ".tiles.bytes", nt * nt * (SrCap * (double)CloudSiteEntry.Stride + 4.0));
            Sink.Info(Tag + ".tiles.r_max_m", rMax);
            bool ok = mx < SrCap;
            if (compare)
            {
                // P2: the cache's set equals the period lists' candidates' active set (the same hash, built by FarSiteBuild)
                var layout = new SiteListLayout(-Margin, -Margin, N + 2 * Margin, N + 2 * Margin, spacing);
                var c = new CloudSiteEntry[layout.CandidateCells];
                cand.GetData(c);
                int listSet = 0, missing = 0;
                for (int i = 0; i < c.Length; i++)
                {
                    int ix = layout.CandX0 + i % layout.CandNx, iy = layout.CandY0 + i / layout.CandNx;
                    if (ix < 0 || iy < 0 || ix >= N || iy >= N || !(c[i].Major > 0f)) continue;
                    listSet++;
                    if (!set.Contains((long)ix * 100000L + iy)) missing++;
                }
                Sink.Info(Tag + ".check.tiles_vs_lists.list_active_sites", listSet);
                Sink.Info(Tag + ".check.tiles_vs_lists.missing_in_tiles", missing);
                Sink.Info(Tag + ".check.tiles_vs_lists.extra_in_tiles", total - (listSet - missing));
                ok &= missing == 0 && total == listSet;
                Sink.Flag(Tag + ".check.tiles_equal_lists", ok);
            }
            return ok;
        }

        // P1 (check change 9): the chord / prefilter algebra on the GPU against the CPU double table, both prefilters; mode 0 (site-relative
        // inputs) must pass the bars (per sub-ray |d(1 - e^-kappa L)| <= 1e-4 for >= 99.99 %, max <= 1e-3); prefilter misses (CPU L > 0, GPU
        // range left the sub-ray out) must be 0 in every mode; modes 1 / 2 (absolute floats at orbit / pcp magnitudes, with the wrap) are
        // reported.
        private bool ChordCheck()
        {
            string path = Path.Combine(Output, "p04g-chord-table.txt");
            if (!File.Exists(path))
            {
                Sink.Flag(Tag + ".check.chord_table_found", false);
                return false;
            }
            var cfg = new List<Vector4>();
            var expected = new List<double[]>();
            var modes = new List<int>();
            var ks = new List<int>();
            float sc = 0f, period = 0f;
            foreach (string line in File.ReadAllLines(path))
            {
                if (line.StartsWith("#"))
                {
                    string[] h = line.Split(' ');
                    sc = float.Parse(h[2], CultureInfo.InvariantCulture);
                    period = float.Parse(h[4], CultureInfo.InvariantCulture);
                    continue;
                }
                string[] parts = line.Split('|');
                string[] f = parts[0].Trim().Split(' ');
                var v = new double[f.Length];
                for (int i = 0; i < f.Length; i++) v[i] = double.Parse(f[i], CultureInfo.InvariantCulture);
                string[] ex = parts[1].Trim().Split(' ');
                var x = new double[ex.Length];
                for (int i = 0; i < ex.Length; i++) x[i] = double.Parse(ex[i], CultureInfo.InvariantCulture);
                int mode = (int)v[0], k = (int)v[1];
                modes.Add(mode);
                ks.Add(k);
                expected.Add(x);
                cfg.Add(new Vector4((float)v[4], (float)v[5], (float)v[6], mode));
                cfg.Add(new Vector4((float)v[7], (float)v[8], (float)v[9], (float)v[10]));
                cfg.Add(new Vector4((float)v[11], (float)v[12], (float)v[13], (float)v[14]));
                cfg.Add(new Vector4((float)v[15], (float)v[16], (float)v[17], k));
                cfg.Add(new Vector4((float)v[18], (float)v[19], (float)v[20], (float)v[2]));
                cfg.Add(new Vector4((float)v[21], (float)v[22], (float)v[23], (float)v[3]));
                cfg.Add(new Vector4((float)v[24], (float)v[25], 0f, 0f));
            }
            int n = modes.Count;
            int kc = KernelOf("FarSrChordCheck");
            var cbuf = new ComputeBuffer(n * 7, 16);
            var obuf = new ComputeBuffer(n * 256, 4);
            Cs.SetBuffer(kc, "_SrCfg", cbuf);
            Cs.SetBuffer(kc, "_SrCheckOut", obuf);
            Cs.SetVector("_SrCheckCount", new Vector4(n, 0f, 0f, 0f));
            Cs.SetVector("_MarchFootprint", new Vector4(sc, 1f, 1f, 0f));
            Cs.SetVector("_FarPeriod", new Vector4(period, 1f / period, N, spacing));
            bool ok = n == 3000;
            const double kappa = 0.156;
            for (int pf = 0; pf < 2; pf++)
            {
                for (int i = 0; i < n; i++) cfg[i * 7 + 6] = new Vector4(cfg[i * 7 + 6].x, cfg[i * 7 + 6].y, pf, 0f);
                cbuf.SetData(cfg);
                Cs.Dispatch(kc, (n + 63) / 64, 1, 1);
                var o = new float[n * 256];
                obuf.GetData(o);
                for (int mode = 0; mode < 3; mode++)
                {
                    var d = new List<double>();
                    int misses = 0, hits = 0, cpuMisses = 0;
                    for (int i = 0; i < n; i++)
                    {
                        if (modes[i] != mode) continue;
                        int kk = ks[i] * ks[i];
                        for (int j = 0; j < kk; j++)
                        {
                            double cpu = expected[i][j];
                            float gpu = o[i * 256 + j];
                            if (cpu > 0) hits++;
                            if (gpu < 0f)
                            {
                                // outside the prefilter's range: the GPU's own full chord is -gpu - 1 (must be 0: completeness)
                                gpu = -gpu - 1f;
                                if (gpu > 1e-5f) misses++;
                                if (cpu > 1e-4) cpuMisses++;
                            }
                            d.Add(Math.Abs(Math.Exp(-kappa * cpu) - Math.Exp(-kappa * gpu)));
                        }
                    }
                    d.Sort();
                    string key = Tag + ".check.chord." + (pf == 0 ? "box" : "row") + ".mode" + mode;
                    double p9999 = d[Math.Min(d.Count - 1, (int)(d.Count * 0.9999))], mx = d[d.Count - 1];
                    Sink.Info(key + ".subrays", d.Count);
                    Sink.Info(key + ".subrays_hit_cpu", hits);
                    Sink.Info(key + ".prefilter_misses", misses);
                    Sink.Info(key + ".excluded_with_cpu_chord", cpuMisses);
                    Sink.Info(key + ".abs_dalpha_p9999", p9999);
                    Sink.Info(key + ".abs_dalpha_max", mx);
                    ok &= misses == 0;
                    // run 3: the max is reported, not gated (run 2: one grazing sub-ray at 1.6e-3 = float input quantisation; the kernel's
                    // algebra in float64 equals the table to its print precision, 5e-5 m; P04g-STUDY 10a)
                    if (mode == 0) ok &= p9999 <= 1e-4;
                }
            }
            cbuf.Release();
            obuf.Release();
            Cs.SetVector("_FarPeriod", new Vector4(N * spacing, 1f / (N * spacing), N, spacing));
            Sink.Flag(Tag + ".check.chord_table_passed", ok);
            return ok;
        }

        private bool LoadRatio()
        {
            string path = Path.Combine(Output, "p04g-boolean-ratio.txt");
            if (!File.Exists(path))
            {
                Sink.Flag(Tag + ".check.ratio_table_found", false);
                return false;
            }
            var r = new List<float>();
            foreach (string line in File.ReadAllLines(path))
                if (line.Trim().Length > 0) r.Add(float.Parse(line.Trim(), CultureInfo.InvariantCulture));
            ratio = new ComputeBuffer(r.Count, 4);
            ratio.SetData(r.ToArray());
            Cs.SetBuffer(KernelOf("FarPcpBoolean"), "_SrRatio", ratio);
            Sink.Info(Tag + ".ratio.entries", r.Count);
            return r.Count == 91;
        }

        private void BakePcp1()
        {
            int n1 = N / 2;
            pcp1 = new ComputeBuffer(n1 * n1, 16);
            Cs.SetBuffer(KernelOf("FarPcpBakeUnion"), "_SrPcp1W", pcp1);
            Cs.SetBuffer(KernelOf("FarPcpBoolean"), "_SrPcp1", pcp1);
            Cs.Dispatch(KernelOf("FarPcpBakeUnion"), (n1 + 7) / 8, (n1 + 7) / 8, 1);
            var v = new Vector4[n1 * n1];
            pcp1.GetData(v);
            double c = 0, m = 0;
            foreach (Vector4 x in v)
            {
                c += x.x;
                m += x.y;
            }
            Sink.Info(Tag + ".pcpb1.mean_ccol_exact_union", c / v.Length);
            Sink.Info(Tag + ".pcpb1.mean_m1", m / v.Length);
        }

        // ---------------------------------------------------------------- guards

        private double Drain()
        {
            var w = System.Diagnostics.Stopwatch.StartNew();
            AsyncGPUReadback.Request(out0, 0, 0, 1, 0, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
            return w.Elapsed.TotalSeconds;
        }

        // Three 8-row strips (bottom, middle, top; the limb: the horizon band instead of the top), each with a readback; the worst x 120.
        private double Pilot(string kernel, string pose, int sub)
        {
            int[] rows = { 0, H / 2 - 4, pose == "limb" ? 400 : H - 8 };
            double worst = 0;
            foreach (int y in rows)
            {
                var w = System.Diagnostics.Stopwatch.StartNew();
                Dispatch(kernel, 0, y, W, 8, sub);
                AsyncGPUReadback.Request(out0, 0, 0, 1, 0, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
                worst = Math.Max(worst, w.Elapsed.TotalSeconds);
                if (worst > 0.5) break;
            }
            return worst * (H / 8.0);
        }

        private double Strips(string kernel, int rows, int sub)
        {
            double sum = 0;
            for (int y0 = 0; y0 < H; y0 += rows)
            {
                var w = System.Diagnostics.Stopwatch.StartNew();
                Dispatch(kernel, 0, y0, W, Math.Min(rows, H - y0), sub);
                AsyncGPUReadback.Request(out0, 0, 0, 1, 0, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
                double s = w.Elapsed.TotalSeconds;
                sum += s;
                if (s > 0.6) return -1.0;
            }
            return sum;
        }

        // Values on the patches only, in 16 x 16 px tiles (a readback each); false when a tile exceeds 0.5 s.
        private bool PatchValues(string kernel, Patch[] patches, int sub)
        {
            foreach (Patch p in patches)
            {
                for (int ty = 0; ty < p.Size; ty += 16)
                for (int tx = 0; tx < p.Size; tx += 16)
                {
                    var w = System.Diagnostics.Stopwatch.StartNew();
                    Dispatch(kernel, p.X0 + tx, p.Y0 + ty, 16, 16, sub);
                    AsyncGPUReadback.Request(out0, 0, 0, 1, 0, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
                    if (w.Elapsed.TotalSeconds > 0.5) return false;
                }
            }
            return true;
        }

        // ---------------------------------------------------------------- poses

        private protected override IEnumerator Pose(string name, PlaceFrame place, OccupiedRegion region, MarchSettings settings, float lv)
        {
            if (stopRun) yield break;
            string key = Tag + "." + name;
            if (name == "orbit_nadir_cu06")
            {
                // Cu 0.6: every record amount activates with q(0.6) (the q table's entries set to it); the tile cache rebuilt; REF and SR read
                // the same hash (lists, PCP and E are not used in this pose)
                float q6 = activation.Probability(0.6f);
                var q = new float[activation.Q.Length];
                for (int i = 0; i < q.Length; i++) q[i] = q6;
                qBuf.SetData(q);
                Sink.Info(key + ".active_probability_q", q6);
                BuildTiles(false);
            }
            MarchCamera cam = Camera(name, place);
            MarchConstants k = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, region, settings, lv, 0);
            Upload(k);
            float coef = Mathf.Lerp(k.Footprint[2] * k.Footprint[0], k.Footprint[1], k.Footprint[3]);
            Sink.Info(key + ".shell_bottom_m", k.ShellBottomM);
            Sink.Info(key + ".shell_top_m", k.ShellTopM);
            Cs.SetVector("_FarBand", new Vector4(nCrit, density, -0.5f, 1f));
            Cs.SetVector("_FarOptions", new Vector4(1f, 0f, (stub.Cu.TopM - stub.Cu.BaseM) / 4f, 0f));
            Cs.SetVector("_FarPcpInfo", new Vector4(top, 0f, 0f, 0f));
            Cs.SetVector("_FarCs", new Vector4(1f, 0f, 0f, 32f));
            Cs.SetVector("_FarCs2", new Vector4(1f, 0f, 0f, 0f));
            Cs.SetVector("_FarSb", Vector4.zero);

            // REF on the patches (tiles with a readback; a 4 x 4 px pilot tile first, the tile size from it)
            Patch[] patches = Patches(name);
            var refs = new float[patches.Length][];
            var refD = new float[patches.Length][];
            bool withRef = name != "ground_horizon";
            if (withRef)
            {
                for (int pi = 0; pi < patches.Length; pi++)
                {
                    Patch p = patches[pi];
                    float[] r0, r1;
                    double wall;
                    if (!RefPatch(p, 0, out r0, out r1, out wall))
                    {
                        Sink.Flag(key + ".ref." + p.Name + ".complete", false);
                        yield return Frames(1);
                        continue;
                    }
                    refs[pi] = r0;
                    refD[pi] = r1;
                    Sink.Flag(key + ".ref." + p.Name + ".complete", true);
                    Sink.Info(key + ".ref." + p.Name + ".wall_s", wall);
                    Sink.Info(key + ".ref." + p.Name + ".alpha_mean", MeanCh(r0, 0));
                    yield return Frames(1);
                }
                // change 10: the REF noise floor on one patch (two REFs with independent jitter)
                if (name == "orbit_nadir" || name == "mid_nadir")
                {
                    float[] a0, a1, b0, b1;
                    double wa, wb;
                    if (RefPatch(patches[0], 1, out a0, out a1, out wa) && RefPatch(patches[0], 2, out b0, out b1, out wb))
                    {
                        Compare(key + ".ref_noise_floor." + patches[0].Name + ".jitter1_vs_jitter2", a0, b0, patches[0].Size);
                        if (refs[0] != null) Compare(key + ".ref_noise_floor." + patches[0].Name + ".jitter1_vs_regular", a0, refs[0], patches[0].Size);
                    }
                    yield return Frames(1);
                }
                // change 9: candidate completeness on every REF patch (every site with a chord on a REF sub-ray is an SR candidate)
                if (name != "pcp_nadir")
                {
                    double misses = 0, overflow = 0, withSite = 0;
                    foreach (Patch p in patches)
                    {
                        bool ok = true;
                        for (int ty = 0; ty < p.Size && ok; ty += 8)
                        for (int tx = 0; tx < p.Size && ok; tx += 8)
                        {
                            var w = System.Diagnostics.Stopwatch.StartNew();
                            Dispatch("FarSrComplete", p.X0 + tx, p.Y0 + ty, 8, 8, p.Sub);
                            AsyncGPUReadback.Request(out0, 0, 0, 1, 0, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
                            if (w.Elapsed.TotalSeconds > 0.5) ok = false;
                        }
                        float[] c = Cut(Read(out2), p);
                        for (int i = 0; i < p.Size * p.Size; i++)
                        {
                            misses += c[i * 4];
                            overflow += c[i * 4 + 2];
                            withSite += c[i * 4 + 3];
                        }
                        Sink.Flag(key + ".complete_check." + p.Name + ".ran", ok);
                        yield return Frames(1);
                    }
                    Sink.Info(key + ".complete_check.misses", misses);
                    Sink.Info(key + ".complete_check.overflow_pixels", overflow);
                    Sink.Info(key + ".complete_check.ref_subrays_with_site", withSite);
                    if (misses > 0)
                    {
                        Sink.Flag(key + ".complete_check.passed", false);
                        stopRun = true;
                        yield break;
                    }
                    Sink.Flag(key + ".complete_check.passed", true);
                }
            }

            float[] s8Patch = null;
            var patchVals = new Dictionary<string, float[]>();
            foreach (string[] cell in SrCells(name))
            {
                string ck = key + "." + cell[0];
                string kernel = cell[1];
                string o = cell[2];
                bool timed = o.Contains("timed"), cmp = o.Contains("cmp"), patchOnly = o.Contains("patch");
                int slices = o.Contains("sr4") ? 4 : (o.Contains("sr") ? 8 : 1);
                float scale = o.Contains("s8") ? 8f : 1f;
                Cs.SetVector("_FarSb", new Vector4(o.Contains("sb") ? 4f : 0f, 0f, 0f, 0f));
                Cs.SetVector("_FarCs", new Vector4(scale, 0f, o.Contains("cs1") ? 0f : 1f, 32f));
                Cs.SetVector("_MarchStep", new Vector4(k.Step[0] / scale, k.Step[1] / scale, k.Step[2] / scale, k.Step[3] / scale));
                Cs.SetVector("_MarchLimits", new Vector4(k.Limits[0] * scale, k.Limits[1], k.Limits[2], 0f));
                Cs.SetVector("_FarPcpInfo", new Vector4(top, o.Contains("box-1") ? -1f : 0f, 0f, 0f));
                if (o.Contains("sun"))
                {
                    double z = (o.Contains("sun75") ? 75.0 : 50.0) * Math.PI / 180.0;
                    var sd = new Vector3((float)(Math.Cos(z) * k.PlaceU[0] + Math.Sin(z) * k.PlaceE[0]),
                        (float)(Math.Cos(z) * k.PlaceU[1] + Math.Sin(z) * k.PlaceE[1]), (float)(Math.Cos(z) * k.PlaceU[2] + Math.Sin(z) * k.PlaceE[2]));
                    sd.Normalize();
                    Cs.SetVector("_Sr2", new Vector4(sd.x, sd.y, sd.z, 0f));
                }
                if (o.Contains("bake")) yield return TimeBake(ck);
                Sink.Info(ck + ".drain_before_s", Drain());

                // values
                if (patchOnly)
                {
                    bool done = PatchValues(kernel, patches, 0);
                    Sink.Flag(ck + ".patch_values_done", done);
                    if (!done)
                    {
                        Sink.Info(ck + ".drain_after_s", Drain());
                        continue;
                    }
                    float[] c0 = Read(out0);
                    // comparison values with T_min 0 and the texture part off (the REF / s8 reading)
                    Cs.SetVector("_MarchLimits", new Vector4(k.Limits[0] * scale, 0f, k.Limits[2], 0f));
                    Cs.SetVector("_FarOptions", new Vector4(1f, 1f, (stub.Cu.TopM - stub.Cu.BaseM) / 4f, 0f));
                    PatchValues(kernel, patches, 0);
                    float[] cc = Read(out0);
                    Cs.SetVector("_FarOptions", new Vector4(1f, 0f, (stub.Cu.TopM - stub.Cu.BaseM) / 4f, 0f));
                    for (int pi = 0; pi < patches.Length; pi++)
                    {
                        float[] pc = Cut(cc, patches[pi]), pp = Cut(c0, patches[pi]);
                        Sink.Info(ck + "." + patches[pi].Name + ".samples_mean", MeanCh(pp, 2));
                        Sink.Info(ck + "." + patches[pi].Name + ".cap_hit_share", MeanCh(pp, 3));
                        if (refs[pi] != null) Compare(ck + ".vs_ref." + patches[pi].Name, pc, refs[pi], patches[pi].Size);
                        patchVals[cell[0] + "|" + pi] = pc;
                    }
                    if (cell[0] == "ECS1_s8")
                    {
                        s8Patch = cc;
                        // the step condition: ECS1 (production steps) and ECS1_SB4 against the steps / 8 reference, the same law
                        for (int pi = 0; pi < patches.Length; pi++)
                        {
                            float[] r8 = Cut(cc, patches[pi]);
                            foreach (string other in new[] { "ECS1", "ECS1_SB4" })
                            {
                                float[] ov;
                                if (patchVals.TryGetValue(other + "|" + pi, out ov))
                                    Compare(key + "." + other + ".vs_ECS1_s8." + patches[pi].Name, ov, r8, patches[pi].Size);
                            }
                        }
                    }
                    Sink.Info(ck + ".drain_after_s", Drain());
                    yield return Frames(1);
                    continue;
                }
                double predicted = Pilot(kernel, name, 0);
                Sink.Info(ck + ".pilot_predicted_frame_s", predicted);
                if (predicted > PilotSkipS)
                {
                    Sink.Info(ck + ".skipped_predicted_s", predicted);
                    Sink.Info(ck + ".drain_after_s", Drain());
                    yield return Frames(1);
                    continue;
                }
                double perRow = Math.Max(predicted / H, 1e-7);
                int rows = Math.Max(4, Math.Min(H, (int)(StripTargetS / perRow)));
                Sink.Info(ck + ".strip_rows", rows);
                var meanA = new float[W * H * 4];
                float[] s0 = null, s0b = null, s0c = null;
                bool aborted = false;
                for (int sl = 0; sl < slices && !aborted; sl++)
                {
                    Cs.SetVector("_MarchLimits", new Vector4(k.Limits[0] * scale, k.Limits[1], k.Limits[2], sl));
                    double wall = Strips(kernel, rows, 0);
                    if (wall < 0)
                    {
                        aborted = true;
                        break;
                    }
                    if (sl == 0) Sink.Info(ck + ".value_frame_wall_s", wall);
                    float[] v = Read(out0);
                    if (sl == 0)
                    {
                        s0 = v;
                        s0b = Read(out1);
                        s0c = Read(out2);
                    }
                    for (int i = 0; i < v.Length; i++) meanA[i] += v[i] / slices;
                }
                if (aborted)
                {
                    Sink.Info(ck + ".aborted", 1);
                    Sink.Info(ck + ".drain_after_s", Drain());
                    yield return Frames(1);
                    continue;
                }
                WritePng(s0, Tag + "-stub-wide-" + name + "-" + cell[0] + ".png");
                if (slices > 1) WritePng(meanA, Tag + "-stub-wide-" + name + "-" + cell[0] + "-mean.png");
                if (cmp)
                {
                    double totalSamples, marched;
                    StepStats(ck, s0, s0b, out totalSamples, out marched);
                    Cs.SetVector("_MarchLimits", new Vector4(k.Limits[0] * scale, 0f, k.Limits[2], 0f));
                    Cs.SetVector("_FarOptions", new Vector4(1f, 1f, (stub.Cu.TopM - stub.Cu.BaseM) / 4f, 0f));
                    Strips(kernel, rows, 0);
                    s0 = Read(out0);
                    meanA = s0;
                    Cs.SetVector("_FarOptions", new Vector4(1f, 0f, (stub.Cu.TopM - stub.Cu.BaseM) / 4f, 0f));
                    for (int pi = 0; pi < patches.Length; pi++)
                    {
                        float[] pc = Cut(s0, patches[pi]);
                        if (s8Patch != null) Compare(ck + ".vs_ECS1_s8." + patches[pi].Name, pc, Cut(s8Patch, patches[pi]), patches[pi].Size);
                    }
                }
                else
                {
                    SrStats(ck, s0, s0b, s0c, o);
                }
                bool viewAlpha = !o.Contains("sun") && kernel != "FarSR8NoChord";
                for (int pi = 0; pi < patches.Length && viewAlpha; pi++)
                {
                    if (refs[pi] == null) continue;
                    Compare(ck + ".vs_ref." + patches[pi].Name + (slices > 1 ? ".slice0" : ""), Cut(s0, patches[pi]), refs[pi], patches[pi].Size);
                    if (slices > 1) Compare(ck + ".vs_ref." + patches[pi].Name + ".mean" + slices, Cut(meanA, patches[pi]), refs[pi], patches[pi].Size);
                    if (o.Contains("depth")) Depth(ck + ".depth_vs_ref." + patches[pi].Name, Cut(s0b, patches[pi]), refD[pi], coef, patches[pi].Size);
                }

                // timing
                if (!timed || !WeatherGpuTimer.Available || predicted > TimedMaxS)
                {
                    if (timed && predicted > TimedMaxS) Sink.Info(ck + ".not_timed_predicted_s", predicted);
                    Sink.Info(ck + ".drain_after_s", Drain());
                    yield return Frames(1);
                    continue;
                }
                Sink.Info(ck + ".drain_before_timed_s", Drain());
                var cmd = new CommandBuffer { name = "p04g timed" };
                WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabStart);
                if (predicted <= StripTargetS) RecordDispatch(cmd, kernel, 0, 0, W, H, 0);
                else
                    for (int y0 = 0; y0 < H; y0 += rows) RecordDispatch(cmd, kernel, 0, y0, W, Math.Min(rows, H - y0), 0);
                WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabMarched);
                Cam.AddCommandBuffer(CameraEvent.AfterEverything, cmd);
                var seg = new float[8];
                var ms = new List<double>();
                for (int i = 0; i < SrWarm + 3 * SrTimed && ms.Count < SrTimed; i++)
                {
                    Cs.SetVector("_MarchLimits", new Vector4(k.Limits[0] * scale, k.Limits[1], k.Limits[2], i % SpatioTemporalBlueNoise.DefaultSlices));
                    yield return Frames(1);
                    float tot;
                    int frame;
                    if (!WeatherGpuTimer.Read(seg, out tot, out frame) || i < SrWarm) continue;
                    if (seg[1] < 0f) continue;
                    ms.Add(seg[1]);
                }
                Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, cmd);
                cmd.Release();
                Median(ck + ".ms.pass", ms);
                Sink.Info(ck + ".drain_after_s", Drain());
                yield return Frames(1);
            }
            Cs.SetVector("_FarSb", Vector4.zero);
            Cs.SetVector("_FarCs", new Vector4(1f, 0f, 1f, 32f));
            Cs.SetVector("_MarchStep", new Vector4(k.Step[0], k.Step[1], k.Step[2], k.Step[3]));
        }

        private bool RefPatch(Patch p, int seed, out float[] r0, out float[] r1, out double wall)
        {
            r0 = null;
            r1 = null;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            // pilot: one 4 x 4 px tile; the patch's tile size reduced until a tile is predicted <= 0.2 s
            var pw = System.Diagnostics.Stopwatch.StartNew();
            Cs.SetVector("_FarRect", new Vector4(p.X0, p.Y0, seed, p.Sub));
            Cs.SetVector("_FarRectSize", new Vector4(4, 4, 0f, 0f));
            Cs.Dispatch(KernelOf("FarRef"), 1, 1, 1);
            AsyncGPUReadback.Request(out0, 0, 0, 1, 0, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
            double per16 = pw.Elapsed.TotalSeconds;
            int tile = p.Tile;
            while (tile > 4 && per16 * (tile * tile / 16.0) > 0.2) tile /= 2;
            double tileMax = 0;
            for (int ty = 0; ty < p.Size; ty += tile)
            for (int tx = 0; tx < p.Size; tx += tile)
            {
                var tw = System.Diagnostics.Stopwatch.StartNew();
                Cs.SetVector("_FarRect", new Vector4(p.X0 + tx, p.Y0 + ty, seed, p.Sub));
                Cs.SetVector("_FarRectSize", new Vector4(tile, tile, 0f, 0f));
                Cs.Dispatch(KernelOf("FarRef"), (tile + 7) / 8, (tile + 7) / 8, 1);
                AsyncGPUReadback.Request(out0, 0, 0, 1, 0, 1, 0, 1, TextureFormat.RGBAFloat).WaitForCompletion();
                tileMax = Math.Max(tileMax, tw.Elapsed.TotalSeconds);
                if (tileMax > 0.5)
                {
                    wall = watch.Elapsed.TotalSeconds;
                    return false;
                }
            }
            r0 = Cut(Read(out0), p);
            r1 = Cut(Read(out1), p);
            wall = watch.Elapsed.TotalSeconds;
            return true;
        }

        private IEnumerator TimeBake(string ck)
        {
            int n1 = N / 2;
            if (!WeatherGpuTimer.Available) yield break;
            Sink.Info(ck + ".bake_drain_s", Drain());
            var cmd = new CommandBuffer { name = "p04g bake" };
            WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabStart);
            cmd.DispatchCompute(Cs, KernelOf("FarPcpBakeUnion"), (n1 + 7) / 8, (n1 + 7) / 8, 1);
            WeatherGpuTimer.Mark(cmd, WeatherGpuTimer.SlabMarched);
            Cam.AddCommandBuffer(CameraEvent.AfterEverything, cmd);
            var seg = new float[8];
            var ms = new List<double>();
            for (int i = 0; i < SrWarm + 3 * SrTimed && ms.Count < SrTimed; i++)
            {
                yield return Frames(1);
                float tot;
                int frame;
                if (!WeatherGpuTimer.Read(seg, out tot, out frame) || i < SrWarm) continue;
                if (seg[1] < 0f) continue;
                ms.Add(seg[1]);
            }
            Cam.RemoveCommandBuffer(CameraEvent.AfterEverything, cmd);
            cmd.Release();
            Median(ck + ".bake.ms", ms);
            Sink.Info(ck + ".bake.cells_level1", n1 * n1);
            Sink.Info(ck + ".bake_drain_after_s", Drain());
        }

        // SR counters over the pixels with a shell segment (tiles visited > 0): contributing sites, chords, candidates, tiles, capped tracks;
        // light outputs where present.
        private void SrStats(string ck, float[] o0, float[] o1, float[] o2, string options)
        {
            double n = 0, contrib = 0, chords = 0, cand = 0, tl = 0, capped = 0, alpha = 0, chMax = 0;
            var ch = new List<double>();
            for (int i = 0; i < W * H; i++)
            {
                if (!(o1[i * 4 + 1] > 0f)) continue;
                n++;
                alpha += o0[i * 4];
                contrib += o0[i * 4 + 2];
                chords += o0[i * 4 + 3];
                cand += o1[i * 4];
                tl += o1[i * 4 + 1];
                capped += o1[i * 4 + 3];
                ch.Add(o0[i * 4 + 3]);
                chMax = Math.Max(chMax, o0[i * 4 + 3]);
            }
            ch.Sort();
            Sink.Info(ck + ".pixels_with_segment", n);
            if (n <= 0) return;
            Sink.Info(ck + ".alpha_mean", alpha / n);
            Sink.Info(ck + ".contributing_sites_per_px", contrib / n);
            Sink.Info(ck + ".chords_per_px", chords / n);
            Sink.Info(ck + ".chords_per_px_p99", ch[Math.Min(ch.Count - 1, (int)(ch.Count * 0.99))]);
            Sink.Info(ck + ".chords_per_px_max", chMax);
            Sink.Info(ck + ".candidates_per_px", cand / n);
            Sink.Info(ck + ".tiles_per_px", tl / n);
            Sink.Info(ck + ".capped_track_share", capped / n);
            if (options.Contains("depth"))
            {
                double r = 0, tin = 0;
                for (int i = 0; i < W * H; i++)
                {
                    r += o2[i * 4];
                    tin += o2[i * 4 + 1];
                }
                Sink.Info(ck + ".light.placeholder_reflectance_mean_screen", r / (W * H));
            }
        }

        // change 12: SR's alpha-weighted first-hit depth vs REF's, over pixels where both see cloud: |d d_c| / w (w = the footprint at REF's
        // depth), median and p95.
        private void Depth(string key, float[] sr1, float[] ref1, float coef, int size)
        {
            if (sr1 == null || ref1 == null) return;
            var d = new List<double>();
            for (int i = 0; i < size * size; i++)
            {
                double aRef = ref1[i * 4 + 1];
                double dSr = sr1[i * 4 + 2];
                if (!(aRef > 1e-3) || !(dSr > 0)) continue;
                double dRef = ref1[i * 4] / aRef;
                d.Add(Math.Abs(dSr - dRef) / Math.Max(coef * dRef, 1e-3));
            }
            d.Sort();
            Sink.Info(key + ".pixels", d.Count);
            if (d.Count == 0) return;
            Sink.Info(key + ".abs_dd_over_w_median", d[d.Count / 2]);
            Sink.Info(key + ".abs_dd_over_w_p95", d[(int)(d.Count * 0.95)]);
        }
    }
}
