using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.Sites;
using UnityEngine;

namespace ReDefinition.WeatherPlayer
{
    // S0 package P04f, PHASE 2 (player only; no production file changed): the clipped-shadow overlap law (CS, S0OverlapLaw.cginc) inside a
    // study copy of the far-study march, on P04d's stub-wide Cu 0.3 field (labelled stub), against the sub-ray REF. Plan:
    // .local/work/s0/P04f-STUDY.md section 9 with P04f-CHECK.md part B and the coordinator's additions (CS with and without the Ed3 base
    // rule; A2F reported apart from e6). Pre-flight: CsShadowShare on the 3 000-configuration table (bar 1e-4, else the run stops).
    // -mode scene -scene s0-overlap-law -out <dir with p04f-shadow-table.txt>. Output lines p04f.*.
    // Cell options: strips / untimed / sample (as P04d); cs = FarMarchCS; plain = the c / k query without Ed3 (production base step);
    // single = the single-population E (else A2F); s8 = every step bound / 8 and N_max x 8; refine = the hidden-site re-query.
    [WeatherScene("s0-overlap-law")]
    public sealed class S0OverlapLawScene : S0FarStudyScene
    {
        private const double MidAltitudeM = 20000.0, GroundAltitudeM = 50.0;
        private const double MidPitchFromNadirDeg = 53.0, GroundPitchDeg = 25.0;
        private const float MaxSweptCells = 32f;
        private RenderTexture out2;

        protected override string Tag { get { return "p04f"; } }
        protected override bool FullP04d { get { return false; } }

        protected override List<string> PoseNames()
        {
            return new List<string> { "orbit_nadir", "mid_nadir", "mid_53", "ground_up", "limb" };
        }

        private protected override MarchCamera Camera(string name, PlaceFrame place)
        {
            double lat = StubPlace.LatitudeDeg, lon = StubPlace.LongitudeDeg;
            switch (name)
            {
                case "mid_nadir":
                    return new MarchCamera(place.Point(lat, lon, MidAltitudeM), place.Up * -1.0, place.North, S0MarchPoses.FovYDeg, S0MarchPoses.Width,
                        S0MarchPoses.Height);
                case "mid_53":
                {
                    double a = MidPitchFromNadirDeg * Math.PI / 180.0;
                    return new MarchCamera(place.Point(lat, lon, MidAltitudeM), place.Up * -Math.Cos(a) + place.North * Math.Sin(a), place.Up,
                        S0MarchPoses.FovYDeg, S0MarchPoses.Width, S0MarchPoses.Height);
                }
                case "ground_up":
                {
                    double a = GroundPitchDeg * Math.PI / 180.0;
                    return new MarchCamera(place.Point(lat, lon, GroundAltitudeM), place.Up * Math.Sin(a) + place.North * Math.Cos(a), place.Up,
                        S0MarchPoses.FovYDeg, S0MarchPoses.Width, S0MarchPoses.Height);
                }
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
                        new Patch { Name = "high", X0 = 822, Y0 = 856, Size = 64, Sub = 16, Tile = 8 },
                    };
                case "ground_up":
                    // pitch 25 deg up, vertical FOV 60: row y sees elevation 25 + atan((y / 480 - 1) tan 30): y 553 -> 30 deg (zenith 60),
                    // 333 -> 15 deg (zenith 75), 226 -> 8 deg (zenith 82); patch centres there
                    return new[]
                    {
                        new Patch { Name = "zenith60", X0 = 822, Y0 = 521, Size = 64, Sub = 16, Tile = 8 },
                        new Patch { Name = "zenith75", X0 = 822, Y0 = 301, Size = 64, Sub = 16, Tile = 8 },
                        new Patch { Name = "zenith82", X0 = 822, Y0 = 194, Size = 64, Sub = 16, Tile = 4 },
                    };
                case "limb":
                    // near_horizon left out: rays with the tangent point inside the layer are not monotone in height (the law's passed-slab
                    // form assumes monotone rays; stated in the study)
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

        protected override string[][] Cells(string pose)
        {
            const string S = "strips,sample";
            switch (pose)
            {
                case "orbit_nadir":
                case "mid_nadir":
                case "mid_53":
                    return new[]
                    {
                        new[] { "E", "FarMarchE", S }, new[] { "Ed3", "FarMarchEd3", S }, new[] { "Ed3_s8", "FarMarchEd3", S + ",untimed,s8" },
                        new[] { "ECS", "FarMarchCS", S + ",cs" }, new[] { "ECSp", "FarMarchCS", S + ",cs,plain" },
                        new[] { "ECS1", "FarMarchCS", S + ",cs,single" }, new[] { "ECSp1", "FarMarchCS", S + ",untimed,cs,plain,single" },
                        new[] { "ECS_s8", "FarMarchCS", S + ",untimed,cs,s8" }, new[] { "ECSp_s8", "FarMarchCS", S + ",untimed,cs,plain,s8" },
                        new[] { "ECS1_s8", "FarMarchCS", S + ",untimed,cs,single,s8" }, new[] { "ECS_refine", "FarMarchCS", S + ",cs,refine" },
                    };
                case "ground_up":
                    return new[]
                    {
                        new[] { "E", "FarMarchE", S }, new[] { "Ed3", "FarMarchEd3", S }, new[] { "ECS", "FarMarchCS", S + ",cs" },
                        new[] { "ECSp", "FarMarchCS", S + ",cs,plain" }, new[] { "ECS1", "FarMarchCS", S + ",cs,single" },
                        new[] { "ECS_s8", "FarMarchCS", S + ",untimed,cs,s8" }, new[] { "ECS1_s8", "FarMarchCS", S + ",untimed,cs,single,s8" },
                    };
                default:   // limb
                    return new[]
                    {
                        new[] { "Ed3", "FarMarchEd3", S + ",untimed" }, new[] { "ECS", "FarMarchCS", S + ",cs,fine" },
                        new[] { "ECSp", "FarMarchCS", S + ",untimed,cs,plain,fine" }, new[] { "ECS1", "FarMarchCS", S + ",untimed,cs,single,fine" },
                        new[] { "ECS_s8", "FarMarchCS", S + ",untimed,cs,s8" },
                    };
            }
        }

        private protected override float CellSetup(string[] cell, MarchConstants k)
        {
            string o = cell[2];
            bool csCell = o.Contains("cs");
            float scale = o.Contains("s8") ? 8f : 1f;
            // smaller strips where the cost is least known (s8: ~8x samples; the limb's CS cells)
            StripRows = o.Contains("s8") || o.Contains("fine") ? 15 : 60;
            Cs.SetVector("_FarCs", new Vector4(scale, csCell && o.Contains("refine") ? 1f : 0f, csCell && o.Contains("single") ? 0f : 1f,
                MaxSweptCells));
            Cs.SetVector("_FarCs2", new Vector4(o.Contains("plain") ? 0f : 1f, 0f, 0f, 0f));
            // step bounds: alpha_max, c_step, h_cell, min step, each / s (the floor's w / 4 term inside FarFloor)
            Cs.SetVector("_MarchStep", new Vector4(k.Step[0] / scale, k.Step[1] / scale, k.Step[2] / scale, k.Step[3] / scale));
            return scale;
        }

        protected override void CellStats(string key, string[] cell, float[] o0, float[] o1)
        {
            if (!cell[2].Contains("cs")) return;
            float[] o2 = ReadRt(out2);
            double samples = 0, evals = 0, ratchet = 0, clamped = 0, visited = 0, refine = 0, hidden = 0, marched = 0;
            int n = o0.Length / 4;
            for (int i = 0; i < n; i++)
            {
                if (!(o0[i * 4 + 2] > 0f)) continue;
                marched++;
                samples += o0[i * 4 + 2];
                evals += o1[i * 4 + 1];
                ratchet += o1[i * 4 + 2];
                clamped += o1[i * 4 + 3];
                visited += o2[i * 4];
                refine += o2[i * 4 + 1];
                hidden += o2[i * 4 + 2];
            }
            Sink.Info(key + ".cs.shadow_evaluations_per_sample", samples > 0 ? evals / samples : 0);
            Sink.Info(key + ".cs.sites_visited_per_sample", samples > 0 ? visited / samples : 0);
            Sink.Info(key + ".cs.shortcut_share_of_visited", visited > 0 ? 1.0 - evals / visited : 0);
            Sink.Info(key + ".cs.ratchet_events", ratchet);
            Sink.Info(key + ".cs.ratchet_events_per_evaluation", evals > 0 ? ratchet / evals : 0);
            Sink.Info(key + ".cs.swept_range_clamped_steps", clamped);
            Sink.Info(key + ".cs.hidden_requeries_per_marched_pixel", marched > 0 ? refine / marched : 0);
            Sink.Info(key + ".cs.steps_q_below_1_at_c0_per_marched_pixel", marched > 0 ? hidden / marched : 0);
        }

        // Pre-flight (check change 6): the GPU's CsShadowShare on the study table, before any cell is read. Pass A: site-relative inputs
        // (box minus site in double, then float): the transcription, bar max |dS| <= 1e-4, else the run stops. Pass B: box and site as
        // absolute floats (the march's input precision at 1e4 m), reported.
        protected override bool PreFlight()
        {
            out2 = new RenderTexture(S0MarchPoses.Width, S0MarchPoses.Height, 0, RenderTextureFormat.ARGBFloat, RenderTextureReadWrite.Linear)
            {
                name = "p04f out2", enableRandomWrite = true, filterMode = FilterMode.Point,
            };
            out2.Create();
            Cs.SetTexture(KernelOf("FarMarchCS"), "_FarOut2", out2);
            Cs.SetVector("_FarCs", new Vector4(1f, 0f, 1f, MaxSweptCells));
            Cs.SetVector("_FarCs2", new Vector4(1f, 0f, 0f, 0f));
            string path = Path.Combine(Output, "p04f-shadow-table.txt");
            if (!File.Exists(path))
            {
                Sink.Flag("p04f.check.table_found", false);
                return false;
            }
            var rows = new List<double[]>();
            foreach (string line in File.ReadAllLines(path))
            {
                if (line.StartsWith("#") || line.Trim().Length == 0) continue;
                string[] f = line.Split(' ');
                var v = new double[f.Length];
                for (int i = 0; i < f.Length; i++) v[i] = double.Parse(f[i], CultureInfo.InvariantCulture);
                rows.Add(v);
            }
            int kc = Cs.FindKernel("FarShadowCheck");
            int nr = rows.Count;
            var cfg = new ComputeBuffer(nr * 5, 16);
            var res = new ComputeBuffer(nr, 4);
            Cs.SetBuffer(kc, "_CsCfg", cfg);
            Cs.SetBuffer(kc, "_CsOut", res);
            Cs.SetVector("_CsCount", new Vector4(nr, 0f, 0f, 0f));
            bool ok = true;
            for (int pass = 0; pass < 2; pass++)
            {
                var data = new Vector4[nr * 5];
                for (int i = 0; i < nr; i++)
                {
                    double[] v = rows[i];
                    data[i * 5] = pass == 0
                        ? new Vector4(0f, 0f, (float)(v[2] - v[0]), (float)(v[3] - v[1]))
                        : new Vector4((float)v[0], (float)v[1], (float)v[2], (float)v[3]);
                    data[i * 5 + 1] = new Vector4((float)v[4], (float)v[5], (float)v[6], (float)v[7]);
                    data[i * 5 + 2] = new Vector4((float)v[8], (float)v[9], (float)v[10], (float)v[11]);
                    data[i * 5 + 3] = new Vector4((float)v[12], (float)v[13], (float)v[16], 0f);
                    data[i * 5 + 4] = new Vector4((float)v[14], (float)v[15], 0f, 0f);
                }
                cfg.SetData(data);
                Cs.Dispatch(kc, (nr + 63) / 64, 1, 1);
                var s = new float[nr];
                res.GetData(s);
                double mx = 0, sum = 0;
                int over = 0;
                for (int i = 0; i < nr; i++)
                {
                    double d = Math.Abs(s[i] - rows[i][17]);
                    if (double.IsNaN(d)) d = 1.0;
                    mx = Math.Max(mx, d);
                    sum += d;
                    if (d > 1e-4) over++;
                }
                string key = "p04f.check." + (pass == 0 ? "site_relative" : "absolute_float");
                Sink.Info(key + ".configurations", nr);
                Sink.Info(key + ".abs_dS_mean", sum / nr);
                Sink.Info(key + ".abs_dS_max", mx);
                Sink.Info(key + ".over_1e-4", over);
                if (pass == 0) ok = mx <= 1e-4 && nr == 3000;
            }
            cfg.Release();
            res.Release();
            Sink.Flag("p04f.check.gpu_shadow_share_within_1e-4", ok);
            return ok;
        }
    }
}
