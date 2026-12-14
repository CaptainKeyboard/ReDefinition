using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.DensityField.Host;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.WeatherPlayer
{
    // S0 P09 V5 FROM A CAPTURE, ONE COMMAND (S0-PLAN P09 done: "one command renders V5 from a capture with ms and sheet; T3 comparator gives
    // 0 on identical inputs and flags an injected 1e-3 change"). The capture folder (the game's S0Probe V5.t3, or the player's p09-capture)
    // is loaded by S0CaptureReplay (the field rebuilt from the capture's inputs and tables cache; its definition hash must be the
    // capture's), the camera set up as the capture's (pixel size, projection, HDR target), the H = 64 frames replayed one render frame each
    // from the restored state, then:
    //   T3 (S0T3, P9-v4 3.6) of the replay against the capture on the cloud buffer (rgba) and on the composited frame (rgb), the merged
    //     distance and d_c by their largest difference; the comparator on identical images (the capture against itself: every number 0) and
    //     against an injected 1e-3 change (x (1 + 1e-3) on the composited frame: flagged); FLIP (criterion 4) by tools/s0_t3_flip.py
    //     (flip-evaluator, LDR on [0, 1]-clamped display values) for every pair, fed into S0T3.Compare: a T3 pass needs all four criteria
    //   the constants: every replayed frame's uploaded constants and frame core values equal the capture's bit for bit
    //   ms: the replay held at the last pose, 60 frames settle, then TimingFrames frames; the field's segments (WeatherGpuTimer,
    //     Atmospheres/Field/<pass>) averaged over the frames that have a reading (p09.seg.frames, about 98 %), the total over the frames with
    //     all five (the span, as the game's SegmentSpanBatches); T1b's player side; with the game's t1b-game.txt in the folder (S0Probe
    //     V5.t1b) the T1b verdict (S0T1b)
    //   the sheet: captured scene colour | captured composited (top), replayed composited | |difference| x 1000 (bottom), half size each
    // READBACK WARNING (P09-CHECK N3): the first run logged "'R32_SFloat' doesn't support ReadPixels usage ... Async GPU readback failed"
    // once per R32 float readback requested WITH TextureFormat.RFloat, although the files held the real values (scene depth, merged distance
    // checked non-trivial by the checker). S0CaptureWriter.Floats now reads R32 targets in their own format (no conversion requested).
    // -mode scene -scene p09-replay -in <capture folder> -atmoBundle <atmospheres.shaders> -tablesDir <folder> -flipTool <tools/s0_t3_flip.py>
    // [-flipPython <python.exe>]. KSP is not involved.
    [WeatherScene("p09-replay")]
    public sealed class P09ReplayScene : WeatherSceneBase
    {
        private const int MarkerBase = 101;
        internal const int TimingFrames = 1000, SettleFrames = 60;

        public override IEnumerator Run()
        {
            string bundle = WeatherPass.Argument("-atmoBundle");
            string folder = WeatherPass.Argument("-in") ?? Path.Combine(Output, "capture-V5");
            bool given = !string.IsNullOrEmpty(bundle) && File.Exists(bundle) && File.Exists(Path.Combine(folder, S0Capture.RecordFile));
            Sink.Flag("p09.inputs_given", given);
            if (!given) yield break;
            AtmosphereShaders.Reset(bundle);
            string error;
            float t0 = Time.realtimeSinceStartup;
            // Medium: the tier of the game's captures on the A4500 and of the player's p09-capture (P09CaptureScene)
            S0CaptureReplay replay = S0CaptureReplay.Load(folder, null, WeatherPass.Argument("-tablesDir") ?? Path.Combine(Output, "field-tables"),
                FieldHostFrame.TierMedium, out error);
            Sink.Flag("p09.loaded", replay != null);
            if (replay == null)
            {
                Debug.Log("WEATHERPLAYER p09: " + error);
                yield break;
            }
            S0Capture c = replay.Capture;
            Sink.Info("p09.load_s", Time.realtimeSinceStartup - t0);
            Debug.Log("WEATHERPLAYER p09: capture " + folder + " from " + c.Source + "; " + c.Label + "; tables " + replay.Build.TablesNote);
            RenderTexture target = P09Player.Target(c.Width, c.Height, c.Hdr);
            Cam.targetTexture = target;
            Cam.projectionMatrix = replay.Projection();
            Sink.Flag("p09.colour_space_equal", c.ColourSpace == QualitySettings.activeColorSpace.ToString());
            bool timed = WeatherGpuTimer.Start();
            Sink.Flag("p09.timers_available", timed);
            FieldHostRenderer.SegmentMark = (cb, k) => WeatherGpuTimer.Mark(cb, MarkerBase + k);
            try
            {
                if (!replay.Begin(out error))
                {
                    Sink.Flag("p09.begun", false);
                    Debug.Log("WEATHERPLAYER p09: " + error);
                    yield break;
                }
                int drawn = 0;
                while (!replay.ReplayDone)
                {
                    if (FieldHostPlan.TouchesScreen(replay.StepFrame(Cam))) drawn++;
                    yield return Frames(1);
                }
                Sink.AtLeast("p09.replayed_frames_drawn", drawn, S0Capture.H);
                Sink.AtMost("p09.constants_mismatch_frames", replay.ConstantsMismatchFrames, 0);
                Sink.AtMost("p09.core_mismatch_frames", replay.CoreMismatchFrames, 0);
                Sink.Info("p09.constants_compared", replay.ConstantsCompared);
                if (replay.FirstMismatch != null) Debug.Log("WEATHERPLAYER p09: first mismatch: " + replay.FirstMismatch);

                // the last replayed frame's outputs (its GPU work is done: this step runs in the next frame, before its passes)
                int w = c.Width, h = c.Height, ch;
                float[] cloud = S0CaptureWriter.Floats(replay.Renderer.AccumulatedColour, TextureFormat.RGBAFloat);
                float[] dist = S0CaptureWriter.Floats(replay.Renderer.AccumulatedDistance, TextureFormat.RFloat);
                float[] merged = S0CaptureWriter.Floats(replay.Renderer.MergedDistance, TextureFormat.RFloat);
                float[] colour = S0CaptureWriter.Floats(target, TextureFormat.RGBAFloat);
                float[] capCloud = c.ReadImage(folder, S0Capture.OutCloud, out ch);
                float[] capColour = c.ReadImage(folder, S0Capture.OutColour, out ch);
                float[] capDist = c.ReadImage(folder, S0Capture.OutDistance, out ch);
                float[] capMerged = c.ReadImage(folder, S0Capture.OutMerged, out ch);
                float[] capScene = c.ReadImage(folder, S0Capture.SceneColour, out ch);
                Directory.CreateDirectory(Output);
                PinFiles.WriteFloat32(Path.Combine(Output, "p09-replay-colour.npy"), h, w, 4, colour);
                PinFiles.WriteFloat32(Path.Combine(Output, "p09-replay-cloud.npy"), h, w, 4, cloud);

                // T3 criterion 4 (P09-CHECK N2): FLIP through NVIDIA's reference implementation (tools/s0_t3_flip.py, LDR on values clamped to
                // [0, 1] as sRGB display values) for every pair below; a missing FLIP leaves the T3 result incomplete (never passed)
                string capColourFile = Path.Combine(folder, c.Blob(S0Capture.OutColour).File), capCloudFile = Path.Combine(folder, c.Blob(S0Capture.OutCloud).File);
                Dictionary<string, double> flip = Flip(new[]
                {
                    "--pair", "composited", capColourFile, Path.Combine(Output, "p09-replay-colour.npy"),
                    "--pair", "cloud", capCloudFile, Path.Combine(Output, "p09-replay-cloud.npy"),
                    "--pair", "identical", capColourFile, capColourFile,
                    "--inject", "injected", capColourFile, S0T3.Injected.ToString("R", CultureInfo.InvariantCulture),
                });
                Sink.Flag("p09.t3.flip_computed", flip.Count == 4);
                S0T3Result tCloud = S0T3.Compare(capCloud, cloud, w, h, 4, 4, Get(flip, "cloud"));
                S0T3Result tColour = S0T3.Compare(capColour, colour, w, h, 4, 3, Get(flip, "composited"));
                Report("p09.t3.cloud", tCloud);
                Report("p09.t3.composited", tColour);
                Sink.Flag("p09.t3.cloud_passed", tCloud.Passed);
                Sink.Flag("p09.t3.composited_passed", tColour.Passed);
                Sink.AtMost("p09.merged_max_abs_m", MaxAbs(capMerged, merged), 0.0);
                Sink.AtMost("p09.dc_max_abs_m", MaxAbs(capDist, dist), 0.0);
                Sink.Info("p09.cloud_cover_share", CoverShare(capCloud));

                // the comparator itself: identical inputs give 0 (FLIP included); the injected 1e-3 change is flagged
                S0T3Result same = S0T3.Compare(capColour, capColour, w, h, 4, 3, Get(flip, "identical"));
                Sink.AtMost("p09.t3.identical.p999", same.P999, 0.0);
                Sink.AtMost("p09.t3.identical.mean", same.Mean, 0.0);
                Sink.AtMost("p09.t3.identical.max_tile", same.MaxTile, 0.0);
                Sink.AtMost("p09.t3.identical.flip", same.FlipComputed ? same.FlipMean : double.NaN, 0.0);
                Sink.Flag("p09.t3.identical.passed", same.Passed);
                S0T3Result injected = S0T3.Compare(capColour, S0T3.Inject(capColour, S0T3.Injected), w, h, 4, 3, Get(flip, "injected"));
                Report("p09.t3.injected", injected);
                Sink.Flag("p09.t3.injected_flagged", !injected.NoFailure);
                S0T3Result injectedCloud = S0T3.Compare(capCloud, S0T3.Inject(capCloud, S0T3.Injected), w, h, 4, 4);
                Report("p09.t3.injected_cloud", injectedCloud);
                Sink.Info("p09.t3.injected_cloud_flagged", injectedCloud.NoFailure ? 0 : 1);

                Sheet(Path.Combine(Output, "p09-sheet.png"), capScene, capColour, colour, w, h);
                Sink.Flag("p09.sheet_written", File.Exists(Path.Combine(Output, "p09-sheet.png")));

                // ms: the held pose, settle, then the segments
                for (int i = 0; i < SettleFrames; i++)
                {
                    replay.StepFrame(Cam);
                    yield return Frames(1);
                }
                var segments = new List<float[]>();
                for (int i = 0; i < TimingFrames; i++)
                {
                    replay.StepFrame(Cam);
                    yield return Frames(1);
                    var seg = new float[8];
                    float total;
                    int frame;
                    if (WeatherGpuTimer.Read(seg, out total, out frame)) segments.Add(seg);
                }
                double sum = Segments(segments);
                Sink.Info("p09.seg.total_ms", sum);
                Sink.Flag("p09.v5_rendered_from_capture", drawn >= S0Capture.H && timed && !double.IsNaN(sum));
                Debug.Log("WEATHERPLAYER p09: V5 from the capture: " + sum.ToString("0.000", CultureInfo.InvariantCulture) + " ms field total over "
                          + segments.Count + " frames; T3 cloud " + tCloud.Line() + "; composited " + tColour.Line());

                // T1b with the game's side when the folder has it
                double game = GameTotalMs(Path.Combine(folder, "t1b-game.txt"));
                if (!double.IsNaN(game))
                {
                    double diff, factor;
                    bool pass = S0T1b.Passes(game, sum, out diff, out factor);
                    Sink.Info("p09.t1b.game_ms", game);
                    Sink.Info("p09.t1b.difference", diff);
                    Sink.Info("p09.t1b.factor_game_over_player", factor);
                    Sink.Flag("p09.t1b.passed", pass);
                }
                else Debug.Log("WEATHERPLAYER p09: no game side of T1b in the folder (t1b-game.txt): the player's ms only");
            }
            finally
            {
                FieldHostRenderer.SegmentMark = null;
                replay.Dispose();
                Cam.ResetProjectionMatrix();
                Cam.targetTexture = Target;
                target.Release();
                AtmosphereShaders.Reset();
            }
        }

        private void Report(string p, S0T3Result r)
        {
            Sink.Info(p + ".p999", r.P999);
            Sink.Info(p + ".mean", r.Mean);
            Sink.Info(p + ".max_tile", r.MaxTile);
            Sink.Info(p + ".max_abs", r.MaxAbs);
            Sink.Info(p + ".non_finite", r.NonFinite);
            Sink.Info(p + ".flip", r.FlipComputed ? r.FlipMean : double.NaN);
            Sink.Info(p + ".complete", r.Complete ? 1 : 0);
            Debug.Log("WEATHERPLAYER " + p + ": " + r.Line());
        }

        // Runs tools/s0_t3_flip.py (-flipTool <path>, -flipPython <python.exe>, default "python") with these arguments; name -> FLIP mean.
        // Empty where the tool or flip_evaluator is missing (the T3 results then stay incomplete).
        private Dictionary<string, double> Flip(string[] args)
        {
            var result = new Dictionary<string, double>();
            string tool = WeatherPass.Argument("-flipTool");
            if (string.IsNullOrEmpty(tool) || !File.Exists(tool))
            {
                Debug.Log("WEATHERPLAYER p09: no FLIP tool (-flipTool tools/s0_t3_flip.py): T3 stays incomplete");
                return result;
            }
            string outFile = Path.Combine(Output, "p09-flip.txt");
            var a = new System.Text.StringBuilder();
            a.Append('"').Append(tool).Append('"');
            foreach (string s in args) a.Append(" \"").Append(s).Append('"');
            a.Append(" --out \"").Append(outFile).Append('"');
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo(WeatherPass.Argument("-flipPython") ?? "python", a.ToString())
                    { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
                using (System.Diagnostics.Process p = System.Diagnostics.Process.Start(psi))
                {
                    string so = p.StandardOutput.ReadToEnd(), se = p.StandardError.ReadToEnd();
                    p.WaitForExit();
                    Debug.Log("WEATHERPLAYER p09: FLIP tool exit " + p.ExitCode + "\n" + so + se);
                    Sink.Info("p09.t3.flip_tool_exit", p.ExitCode);
                    if (p.ExitCode != 0 || !File.Exists(outFile)) return result;
                }
                foreach (string line in File.ReadAllLines(outFile))
                {
                    string[] w = line.Split(' ');
                    double v;
                    if (w.Length >= 2 && double.TryParse(w[1], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) result[w[0]] = v;
                    if (w.Length >= 4) Sink.Info("p09.t3.flip_clamped_share." + w[0], Math.Max(double.Parse(w[2], CultureInfo.InvariantCulture), double.Parse(w[3], CultureInfo.InvariantCulture)));
                }
            }
            catch (Exception e)
            {
                Debug.Log("WEATHERPLAYER p09: the FLIP tool failed: " + e.GetType().Name + ": " + e.Message);
            }
            return result;
        }

        private static double Get(Dictionary<string, double> d, string key)
        {
            double v;
            return d.TryGetValue(key, out v) ? v : double.NaN;
        }

        // The mean of every segment over the frames that have it; the total is the mean over the frames with ALL five segments of their
        // sum (the span from the first marker to the last: the game's SegmentSpanBatches estimator, P09-CHECK T1b note).
        private double Segments(List<float[]> frames)
        {
            double spanSum = 0.0;
            int spanFrames = 0;
            foreach (float[] seg in frames)
            {
                double s = 0.0;
                bool all = true;
                for (int k = 1; k < FieldHostRenderer.SegmentNames.Length; k++)
                {
                    if (seg[k] < 0f) all = false;
                    s += seg[k];
                }
                if (!all) continue;
                spanSum += s;
                spanFrames++;
            }
            Sink.Info("p09.seg.span_frames", spanFrames);
            for (int k = 1; k < FieldHostRenderer.SegmentNames.Length; k++)
            {
                double s = 0.0;
                int n = 0;
                foreach (float[] seg in frames)
                    if (seg[k] >= 0f)
                    {
                        s += seg[k];
                        n++;
                    }
                double mean = n > 0 ? s / n : double.NaN;
                Sink.Info("p09.seg." + FieldHostRenderer.SegmentNames[k].Substring("Atmospheres/Field/".Length).ToLowerInvariant() + "_ms", mean);
            }
            Sink.Info("p09.seg.frames", frames.Count);
            return spanFrames > 0 ? spanSum / spanFrames : double.NaN;
        }

        private static double GameTotalMs(string path)
        {
            if (!File.Exists(path)) return double.NaN;
            foreach (string line in File.ReadAllLines(path))
            {
                string[] w = line.Split(' ');
                double v;
                if (w.Length >= 2 && w[0] == "total" && double.TryParse(w[1], NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return v;
            }
            return double.NaN;
        }

        private static double MaxAbs(float[] a, float[] b)
        {
            double m = 0.0;
            for (int i = 0; i < a.Length; i++)
            {
                double d = Math.Abs((double)a[i] - b[i]);
                if (double.IsNaN(d)) return double.PositiveInfinity;
                m = Math.Max(m, d);
            }
            return m;
        }

        private static double CoverShare(float[] cloud)
        {
            int n = 0;
            for (int i = 3; i < cloud.Length; i += 4)
                if (cloud[i] > 0.01f) n++;
            return n / (double)(cloud.Length / 4);
        }

        // Four half-size panels: top captured scene | captured composited; bottom replayed composited | |difference| x 1000.
        private static void Sheet(string path, float[] scene, float[] captured, float[] replayed, int w, int h)
        {
            int pw = w / 2, ph = h / 2;
            var tex = new Texture2D(2 * pw, 2 * ph, TextureFormat.RGBA32, false);
            var px = new Color32[4 * pw * ph];
            for (int y = 0; y < ph; y++)
            for (int x = 0; x < pw; x++)
            {
                int s = 4 * ((2 * y) * w + 2 * x);
                // rows bottom first: the bottom half of the sheet is y < ph
                px[y * 2 * pw + x] = C(replayed, s, 1f);
                px[y * 2 * pw + pw + x] = Diff(captured, replayed, s);
                px[(y + ph) * 2 * pw + x] = C(scene, s, 1f);
                px[(y + ph) * 2 * pw + pw + x] = C(captured, s, 1f);
            }
            tex.SetPixels32(px);
            tex.Apply(false);
            File.WriteAllBytes(path, tex.EncodeToPNG());
            UnityEngine.Object.Destroy(tex);
        }

        private static Color32 C(float[] v, int i, float k)
        {
            return new Color32(B(v[i] * k), B(v[i + 1] * k), B(v[i + 2] * k), 255);
        }

        private static Color32 Diff(float[] a, float[] b, int i)
        {
            float d = Math.Max(Math.Abs(a[i] - b[i]), Math.Max(Math.Abs(a[i + 1] - b[i + 1]), Math.Abs(a[i + 2] - b[i + 2]))) * 1000f;
            byte v = B(d);
            return new Color32(v, v, v, 255);
        }

        private static byte B(float v)
        {
            if (float.IsNaN(v)) return 255;
            return (byte)Mathf.Clamp(Mathf.RoundToInt(v * 255f), 0, 255);
        }
    }
}
