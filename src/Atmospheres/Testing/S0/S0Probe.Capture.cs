using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using ReDefinition.Atmospheres.DensityField.Host;
using ReDefinition.Atmospheres.Sites;
using UnityEngine;

namespace ReDefinition.Atmospheres
{
    // S0 P09 THE PROBE'S CAPTURE AND T1b CELLS (S0-PLAN P09; K1 "T3 on the stub; T1b"):
    //   V5.t3   the composite-point capture at V5 with our clouds on (S0CaptureWriter on S0FieldHost.PoseTap and
    //           FieldHostRenderer.CompositePoint): H = 64 drawing frames, written to <DumpFolder>/<start>-capture-V5 (stub-labelled). T3's
    //           verdict is the player's (p09-replay replays it and compares; C rule 19: player look verdicts only where T3 passed).
    //   V5.t1b  T1b's game side: the live host OFF, the capture's frame replayed on the flight camera by S0CaptureReplay with the host's own
    //           CPU field (S0FieldHost.Built), held at the last pose; the segments Atmospheres/Field/<pass> over >= 1 000 frames; the means go
    //           to the capture folder (t1b-game.txt) for the player's verdict. The replay also checks in the game that its constants equal the
    //           capture's bit for bit (the same machine and Mono: any difference is a defect of the capture or the restore).
    internal sealed partial class S0Probe
    {
        internal const string T1bGameFile = "t1b-game.txt";
        private const double CaptureTimeoutS = 20.0;
        private string captureFolder;

        private IEnumerable<ProbeWait> CaptureCell(S0View view, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            foreach (ProbeWait w in SwitchClouds(true)) yield return w;
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            MarkDraws();
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
            Emit(p + "host_draws", scenes.Waited);
            var writer = new S0CaptureWriter();
            S0Capture record = null;
            try
            {
                FieldHostRenderer.CompositePoint = writer.OnCompositePoint;
                S0FieldHost.PoseTap = writer.OnPose;
                writer.Arm();
                foreach (ProbeWait w in scenes.WaitFor(() => writer.Done, CaptureTimeoutS)) yield return w;
                FieldHostRenderer.CompositePoint = null;
                S0FieldHost.PoseTap = null;
                Emit(p + "recorded", writer.Recorded);
                Emit(p + "frames", writer.FramesRecorded);
                if (!writer.Recorded)
                {
                    Row(p + "failure", writer.Failure ?? "timed out after " + CaptureTimeoutS.ToString("0", CultureInfo.InvariantCulture) + " s");
                    yield break;
                }
                FieldBuild built = S0FieldHost.Built;
                Camera cam = FlightCamera.fetch != null ? FlightCamera.fetch.mainCamera : null;
                if (built == null || cam == null)
                {
                    Row(p + "failure", built == null ? "the host has no build" : "no flight camera");
                    yield break;
                }
                var meta = new S0Capture
                {
                    Source = "game KSP " + Application.version, Start = start, View = view.DataLine, Label = StubPlace.ViewDataLine,
                    Inputs = built.Inputs, DefinitionHash = built.DefinitionHash, TablesNote = built.TablesNote ?? "",
                    Projection = Floats(cam.projectionMatrix), Hdr = cam.allowHDR, ColourSpace = QualitySettings.activeColorSpace.ToString(),
                };
                string folder = Path.Combine(Folder(), start + "-capture-" + view.Id);
                double t0 = Elapsed;
                record = writer.Write(folder, meta);
                Emit(p + "write_s", Elapsed - t0);
                Emit(p + "written", record != null);
                if (record == null)
                {
                    Row(p + "failure", writer.Failure ?? "the write failed");
                    yield break;
                }
                captureFolder = folder;
                Row(p + "folder", Path.GetFileName(folder));
                Emit(p + "mb", FolderBytes(folder) / (1024.0 * 1024.0));
                Emit(p + "depth_changed_px", record.DepthChangedPixels);
                Emit(p + "constants_per_frame", record.Frames[0].Constants.Count);
                Emit(p + "history_live", record.State.HistoryLive);
                Emit(p + "relaying", record.State.Lay.HasFill);
                Row(p + "definition_hash", record.DefinitionHash.ToString("x16"));
                List<string> removed = S0Captures.Prune(Folder(), S0Captures.CapBytes);
                if (removed.Count > 0) Emit("S0.captures.pruned", removed.Count);
            }
            finally
            {
                FieldHostRenderer.CompositePoint = null;
                S0FieldHost.PoseTap = null;
                writer.Dispose();
            }
        }

        private IEnumerable<ProbeWait> T1bCell(S0View view, string p)
        {
            if (captureFolder == null || !File.Exists(Path.Combine(captureFolder, S0Capture.RecordFile)))
            {
                Row(p + "state", "skipped: no capture (V5.t3)");
                yield break;
            }
            FieldBuild built = S0FieldHost.Built;
            if (built == null)
            {
                Row(p + "state", "skipped: the host has no build");
                yield break;
            }
            // the live host off: only the replay draws (its field is the host's own CPU field, kept while the host is off)
            foreach (ProbeWait w in SwitchClouds(false)) yield return w;
            foreach (ProbeWait w in PlaceView(view)) yield return w;
            yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
            string error;
            double t0 = Elapsed;
            // the tier in force: the one the game host bound the captured frames at (S0FieldHost)
            S0CaptureReplay replay = S0CaptureReplay.Load(captureFolder, built, null, (int)QualityProfile.Effective(), out error);
            if (replay == null)
            {
                Row(p + "state", "refused: " + error);
                yield break;
            }
            Camera cam = FlightCamera.fetch != null ? FlightCamera.fetch.mainCamera : null;
            Camera.CameraCallback preCull = null;
            int drawn = 0;
            try
            {
                if (cam == null || cam.pixelWidth != replay.Capture.Width || cam.pixelHeight != replay.Capture.Height)
                {
                    Row(p + "state", "refused: the flight camera is " + (cam == null ? "missing" : cam.pixelWidth + "x" + cam.pixelHeight) + ", the capture "
                                     + replay.Capture.Width + "x" + replay.Capture.Height + " (T1b: the same pixel count)");
                    yield break;
                }
                Emit(p + "projection_equal", Equal(Floats(cam.projectionMatrix), replay.Capture.Projection));
                if (!replay.Begin(out error))
                {
                    Row(p + "state", "refused: " + error);
                    yield break;
                }
                Emit(p + "load_s", Elapsed - t0);
                preCull = c =>
                {
                    if (c != cam) return;
                    if (FieldHostPlan.TouchesScreen(replay.StepFrame(c))) drawn++;
                };
                Camera.onPreCull += preCull;
                foreach (ProbeWait w in scenes.WaitFor(() => replay.ReplayDone, 30.0)) yield return w;
                Emit(p + "replayed", replay.ReplayDone);
                Emit(p + "constants_mismatch_frames", replay.ConstantsMismatchFrames);
                Emit(p + "core_mismatch_frames", replay.CoreMismatchFrames);
                Emit(p + "constants_compared", replay.ConstantsCompared);
                if (replay.FirstMismatch != null) Row(p + "first_mismatch", replay.FirstMismatch);
                yield return ProbeWait.Seconds(1.0);
                var list = new List<G0Window>();
                foreach (ProbeWait w in SegmentWindow(list)) yield return w;
                Segments(p, list);
                BatchSummary frame = Pool(list, x => x.FrameBatches(f => f.FrameMs));
                Summary(p + "frame", frame);
                Emit(p + "drawn", drawn);
                WriteT1bGame(list);
            }
            finally
            {
                if (preCull != null) Camera.onPreCull -= preCull;
                replay.Dispose();
            }
        }

        // The game's segment means into the capture folder (the player's p09-replay reads them for the T1b verdict).
        private void WriteT1bGame(List<G0Window> windows)
        {
            var b = new StringBuilder();
            b.Append("# T1b game side (S0Probe V5.t1b): the capture's frame replayed on the flight camera, mean ms per segment over the window\n");
            for (int k = 1; k < FieldHostRenderer.SegmentNames.Length; k++)
            {
                int kk = k;
                BatchSummary s = Pool(windows, w => w.SegmentBatches(kk));
                int frames = 0;
                foreach (G0Window w in windows) frames += w.SegmentFrames(kk);
                b.Append(FieldHostRenderer.SegmentNames[k]).Append(' ').Append(s.Mean.ToString("G9", CultureInfo.InvariantCulture)).Append(' ').Append(frames).Append('\n');
            }
            BatchSummary total = Pool(windows, w => w.SegmentSpanBatches());
            b.Append("total ").Append(total.Mean.ToString("G9", CultureInfo.InvariantCulture)).Append(" 0\n");
            File.WriteAllText(Path.Combine(captureFolder, T1bGameFile), b.ToString());
        }

        private static float[] Floats(Matrix4x4 m)
        {
            var v = new float[16];
            for (int i = 0; i < 16; i++) v[i] = m[i];
            return v;
        }

        private static bool Equal(float[] a, float[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (!a[i].Equals(b[i])) return false;
            return true;
        }

        private static long FolderBytes(string folder)
        {
            long n = 0;
            foreach (string f in Directory.GetFiles(folder)) n += new FileInfo(f).Length;
            return n;
        }
    }
}
