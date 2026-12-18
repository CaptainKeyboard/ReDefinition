using System.Collections.Generic;
using ReDefinition.Atmospheres.DensityField.Host;

namespace ReDefinition.Atmospheres
{
    // D-BATCH-1 THE SWITCH-COMPARE CELLS of the k20b start (S0Cells.K20b): one placed pose, then per probe-switch state (S0Cell.States,
    // "off" first) the switch set, a settle, one segment window of S0Cells.CompareFrames frames (fps, field segments, frame tail) and a
    // picture; rows <p><state>.*. The states:
    //   off   every batch switch off (today's draw)
    //   wide  R3: the march bound widened to the whole shell (S0FieldHost.WideBound)
    // Every switch is off again at the cell's end.
    internal sealed partial class S0Probe
    {
        private static void ApplyState(string state)
        {
            S0FieldHost.WideBound = state == "wide";
        }

        private IEnumerable<ProbeWait> SwitchCompare(S0Cell cell, S0View view, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            try
            {
                ApplyState("off");
                foreach (ProbeWait w in SwitchClouds(true)) yield return w;
                foreach (ProbeWait w in PlaceView(view)) yield return w;
                MarkDraws();
                yield return ProbeWait.Seconds(S0Cells.ViewSettleSeconds);
                foreach (ProbeWait w in scenes.WaitFor(HostDraws, DrawTimeoutS)) yield return w;
                Emit(p + "host_draws", scenes.Waited);
                foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.ChartSettled, ChartSettleTimeoutS)) yield return w;
                Emit(p + "chart_settled", scenes.Waited);
                Row(p + "overcast_force", S0FieldHost.OvercastStatus ?? "");
                string[] states = cell.States ?? new[] { "off" };
                foreach (string s in states)
                {
                    string q = p + s + ".";
                    ApplyState(s);
                    yield return ProbeWait.Seconds(S0Cells.SwitchSettleSeconds);
                    var list = new List<G0Window>();
                    foreach (ProbeWait w in SegmentWindow(list, S0Cells.CompareFrames)) yield return w;
                    Segments(q, list);
                    BatchSummary frame = Pool(list, x => x.FrameBatches(f => f.FrameMs));
                    Summary(q + "frame", frame);
                    Emit(q + "fps", frame.Mean > 0 ? 1000.0 / frame.Mean : double.NaN);
                    FrameTail(q, list);
                    foreach (ProbeWait w in Picture(p, s)) yield return w;
                }
            }
            finally
            {
                ApplyState("off");
            }
        }
    }
}
