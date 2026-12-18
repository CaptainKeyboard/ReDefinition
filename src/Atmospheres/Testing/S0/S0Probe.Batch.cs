using System.Collections.Generic;
using ReDefinition.Atmospheres.DensityField.Host;

namespace ReDefinition.Atmospheres
{
    // D-BATCH-1 THE SWITCH-COMPARE CELLS of the k20b start (S0Cells.K20b): one placed pose, then per probe-switch state (S0Cell.States,
    // "off" first) the switch set, a settle, one segment window of S0Cells.CompareFrames frames (fps, field segments, frame tail) and a
    // picture; rows <p><state>.*. The states:
    //   off   every batch switch off (today's draw)
    //   wide  R3: the march bound widened to the whole shell (S0FieldHost.WideBound)
    //   coarse  GF3: the coarse far level drawn over the whole shell (S0FieldHost.CoarseLevel); rows coarse_ready, rim_diff_mean
    //         (Done < 2/255), the cube's and the chart's build seconds
    //   stubs  the budget gate (D-INTEG-1 (1)): MarchStub with the planned per-step work's stubs (FieldHostRenderer.BudgetStubs); the
    //         bg.* cells run both states on the plain March kernel
    // A cell without a view places the pod itself (S0Cell.PlaceLat ...: GF3's V8 at 5 000 km and the 300 km rim pose).
    // Every switch is off again at the cell's end.
    internal sealed partial class S0Probe
    {
        private static void ApplyState(string state)
        {
            S0FieldHost.WideBound = state == "wide";
            S0FieldHost.CoarseLevel = state == "coarse";
            FieldHostRenderer.BudgetStubs = state == "stubs";
        }

        private IEnumerable<ProbeWait> SwitchCompare(S0Cell cell, S0View view, string p)
        {
            if (!hostDrawing)
            {
                Row(p + "state", "skipped: the host never drew (host.build)");
                yield break;
            }
            // the budget gate compares March with MarchStub: both states on the plain March kernel (no lane-compacted frames)
            bool budget = cell.Id.StartsWith("bg.", System.StringComparison.Ordinal);
            int lanes = FieldHostRenderer.LaneSetting;
            try
            {
                if (budget) FieldHostRenderer.LaneSetting = (int)FieldHostRenderer.LaneMode.Off;
                ApplyState("off");
                foreach (ProbeWait w in SwitchClouds(true)) yield return w;
                if (view != null)
                {
                    foreach (ProbeWait w in PlaceView(view)) yield return w;
                }
                else
                {
                    Row(p + "place", "lat " + cell.PlaceLat.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + " lon "
                                     + cell.PlaceLon.ToString("0.000000", System.Globalization.CultureInfo.InvariantCulture) + ", pod "
                                     + cell.PlaceAltM.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " m, pitch "
                                     + cell.PlacePitchDeg.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " deg down, heading "
                                     + cell.PlaceHeadingDeg.ToString("0", System.Globalization.CultureInfo.InvariantCulture));
                    foreach (ProbeWait w in scenes.Place(cell.Id.Replace('.', '_'), cell.PlaceLat, cell.PlaceLon, cell.PlaceAltM, false, S0Views.CameraDistanceM,
                                 cell.PlacePitchDeg, cell.PlaceHeadingDeg)) yield return w;
                }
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
                    if (s == "coarse")
                    {
                        // GF3: a full cube on the GPU (built with the generator's builds, uploaded over 12 frames)
                        foreach (ProbeWait w in scenes.WaitFor(() => S0FieldHost.CoarseReady, 5.0)) yield return w;
                        Emit(q + "coarse_ready", S0FieldHost.CoarseReady);
                        Emit(q + "rim_diff_mean", S0FieldHost.CoarseRimDifference);
                        Emit(q + "coarse_build_s", S0FieldHost.CoarseBuildSeconds);
                        Emit(q + "build_s", S0FieldHost.FieldI1BuildSeconds);
                    }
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
                if (budget) FieldHostRenderer.LaneSetting = lanes;
            }
        }
    }
}
