using System;
using System.Collections.Generic;
using System.Globalization;

namespace ReDefinition.Atmospheres
{
    // One pixel count of the unit kernels (P9-v4 3.4: C2's counts and lever L5's).
    internal sealed class G0UnitResolution
    {
        internal int Width, Height;
        internal string Label, Why;

        internal int Pixels
        {
            get { return Width * Height; }
        }
    }

    // One kernel's GPU times over a window, and its unit cost with the empty kernel subtracted.
    internal sealed class G0UnitResult
    {
        internal string Id;
        internal int Frames;
        internal double MeanMs = double.NaN, MedianMs = double.NaN, P99Ms = double.NaN, SdMs = double.NaN;
        // (mean - empty mean) * 1e6 / (pixels x 64), and the same from the medians
        internal double NsPerSample = double.NaN, NsPerSampleMedian = double.NaN;
    }

    // THE M2 UNIT-COST TABLE (S0 P10; P9-v4 3.4 M2 and 2.7; G0-UNITCOST-TODO.md): the kernels of G0UnitCost.compute, the pixel counts, the
    // marker slots and the arithmetic of a unit cost. Engine-free: the game's S0Probe (cell menu.m2_kernels), the weather player's
    // p10-units / p08-dry and the unit tests use the same table.
    //   unit cost = (kernel ms - empty ms) / (pixels x 64), in ns per sample; the empty kernel (same groups, one R16F write per pixel) is
    //   subtracted, so the dispatch, the groups and the write are not in the unit.
    // THE FRAME: every kernel once per frame, each between two proxy timestamp markers (segment slot 0 before the first kernel, slot 1 + k
    // after kernel k: the marker id names the kernel, not its place), in an order rotated by one each frame (no kernel always first after the
    // camera's work or always after the same neighbour). All kernels write the one output texture, so the driver serialises them.
    // The TODO's "one dispatch per frame" would take 11 x 4 x 1 000 frames (~6 min of the K1 start, over its admission); the player scene
    // p10-units checks the interleaved times against single dispatches at 1920x1080 (rows p10.single.*).
    internal static class G0UnitTable
    {
        internal const string ComputeName = "G0UnitCost";
        internal const int Samples = 64, GroupSize = 8;
        // the window per pixel count (S0-PLAN P10 done: ">= 1 000 frames") and the warm-up before it. THE TIME CAP: the frame time grows
        // with the pixels (all kernels in every frame), so each window may take its pixel share of TotalCapSeconds, at least MinCapSeconds
        // (the menu's own frame does not shrink with the kernels); the caps (125 s) + the set-up and warm-up keep the cell inside its
        // planned 150 s of the K1 start.
        internal const int FramesPerResolution = 1000, WarmFrames = 30;
        internal const double TotalCapSeconds = 120.0, MinCapSeconds = 15.0;

        internal static double CapSeconds(G0UnitResolution res)
        {
            double all = 0.0;
            foreach (G0UnitResolution r in Resolutions) all += r.Pixels;
            return Math.Max(MinCapSeconds, TotalCapSeconds * res.Pixels / all);
        }

        internal static double CapSecondsSum()
        {
            double s = 0.0;
            foreach (G0UnitResolution r in Resolutions) s += CapSeconds(r);
            return s;
        }

        // The kernels: names as in G0UnitCost.compute's #pragma kernel lines, row ids, and what each unit is.
        internal static readonly string[] Kernels =
        {
            "Empty", "U1cR8", "U1cR8Array", "U1cBc4Array", "U1iR8", "U1iR8Array", "U1iBc4Array", "U2Noise", "U3Layer", "U4Light", "U5Skip",
        };

        internal static readonly string[] Ids =
        {
            "empty", "u1c_r8", "u1c_r8a", "u1c_bc4a", "u1i_r8", "u1i_r8a", "u1i_bc4a", "u2", "u3", "u4", "u5",
        };

        internal static readonly string[] Units =
        {
            "the empty dispatch (subtracted)",
            "3D fetch coherent, 128^3 R8 Texture3D, trilinear",
            "3D fetch coherent, 128^3 R8 Texture2DArray, 2 bilinear + lerp",
            "3D fetch coherent, 128^3 BC4 Texture2DArray, 2 bilinear + lerp",
            "3D fetch incoherent (hashed), 128^3 R8 Texture3D, trilinear",
            "3D fetch incoherent (hashed), 128^3 R8 Texture2DArray",
            "3D fetch incoherent (hashed), 128^3 BC4 Texture2DArray",
            "one 3D gradient-noise octave, analytic",
            "one dense layer of width 16 (16x16 + bias + ReLU, cbuffer weights)",
            "one light step (1 R8 fetch + exp + HG phase)",
            "one march step with empty-space skip (32^3 occupancy, 30 %; 128^3 fetch when occupied)",
        };

        internal const int EmptyIndex = 0;

        // the kernels that read the BC4 array (left out where the device has no BC4)
        internal static bool UsesBc4(int kernel)
        {
            return kernel == 3 || kernel == 6;
        }

        // THE PLAN'S ASSUMED UNIT per kernel in ns (NaN where the plan names none), and its source: what P10's numbers replace.
        internal static readonly double[] PlanNs =
        {
            double.NaN, 0.0054, 0.0054, 0.0054, 0.0054, 0.0054, 0.0054, double.NaN, 0.042, 0.010, 0.025,
        };

        internal static readonly string[] PlanSource =
        {
            "",
            "P3-v4 6 throughput ~185 G/s 3D trilinear; P5-v4 P-COST J1 '1 trilinear cascade fetch ~5.4 ps'",
            "as U1c R8 (the plan has no array or BC4 figure)",
            "as U1c R8 (the plan has no BC4 figure)",
            "as U1c R8 (the plan prices no incoherent fetch apart)",
            "as U1c R8",
            "as U1c R8",
            "none: P3-v4 6 prices queries by fetches + 'ALU ~10' ps per query, no octave figure",
            "P5-v4 P-COST: network math 0.11 ns per evaluation of 1440 FLOP; pro rata for one 16-wide layer (544 FLOP) 0.042 ns (derived)",
            "P5-v4 P-COST: J1 per lit sample ~10 ps (fetch 5.4 + phase ~4)",
            "P5-v4 P-COST: cascade cell C0 '1 fetch + Step' ~25 ps (Step ~20 ps)",
        };

        // the field's measured cost per query in the march (FS19, A4500, 1080p; P06-STAGE3-REPORT 7: 1.74-1.96 ns)
        internal const double FieldQueryNs = 1.96;

        // THE PIXEL COUNTS (P9-v4 3.4; C2; P8-v3's table names Low's size): the native 1080p base first (DECISIONS D-S0-BASE), then Medium
        // 1440p's internal count, Low, lever L5.
        internal static readonly G0UnitResolution[] Resolutions =
        {
            new G0UnitResolution { Width = 1920, Height = 1080, Label = "1920x1080", Why = "Medium 1080p native, 2.07 M px (D-S0-BASE's cost base)" },
            new G0UnitResolution { Width = 1707, Height = 960, Label = "1707x960", Why = "Medium 1440p internal, 1.64 M px (C2)" },
            new G0UnitResolution { Width = 1280, Height = 720, Label = "1280x720", Why = "Low, 0.92 M px (P8-v3 profile table)" },
            new G0UnitResolution { Width = 853, Height = 480, Label = "853x480", Why = "lever L5, 0.41 M px" },
        };

        // The segment slots: 0 before the first kernel, 1 + k after kernel k.
        internal static int Slot(int kernel)
        {
            return 1 + kernel;
        }

        internal static int SlotCount
        {
            get { return Kernels.Length + 1; }
        }

        // The kernels of a frame in their order: the list rotated by the frame's number.
        internal static int[] Order(int frame)
        {
            int n = Kernels.Length;
            var order = new int[n];
            int r = ((frame % n) + n) % n;
            for (int j = 0; j < n; j++) order[j] = (j + r) % n;
            return order;
        }

        internal static int Groups(int pixels)
        {
            return (pixels + GroupSize - 1) / GroupSize;
        }

        // (kernel ms - empty ms) per sample, in ns.
        internal static double NsPerSample(double kernelMs, double emptyMs, int pixels)
        {
            if (pixels <= 0 || double.IsNaN(kernelMs) || double.IsNaN(emptyMs)) return double.NaN;
            return (kernelMs - emptyMs) * 1e6 / ((double)pixels * Samples);
        }

        // Whether a frame's segments hold every kernel that ran (slot 1 + k finite and >= 0).
        internal static bool Complete(double[] segments, bool[] active)
        {
            if (segments == null) return false;
            for (int k = 0; k < Kernels.Length; k++)
            {
                if (!active[k]) continue;
                int s = Slot(k);
                if (s >= segments.Length || double.IsNaN(segments[s]) || segments[s] < 0.0) return false;
            }
            return true;
        }

        // The window's results per kernel: mean, median, p99, sd and frames of each kernel's ms; the unit cost with the empty kernel's mean
        // (median) subtracted. ms[k] null or empty for a kernel that did not run.
        internal static G0UnitResult[] Evaluate(G0UnitResolution res, List<double>[] ms)
        {
            var results = new G0UnitResult[Kernels.Length];
            for (int k = 0; k < Kernels.Length; k++)
            {
                var r = new G0UnitResult { Id = Ids[k] };
                List<double> v = ms != null && k < ms.Length ? ms[k] : null;
                if (v != null && v.Count > 0)
                {
                    var sorted = new List<double>(v);
                    sorted.Sort();
                    double sum = 0.0;
                    foreach (double x in sorted) sum += x;
                    r.Frames = sorted.Count;
                    r.MeanMs = sum / sorted.Count;
                    r.MedianMs = Quantile(sorted, 0.5);
                    r.P99Ms = Quantile(sorted, 0.99);
                    double ss = 0.0;
                    foreach (double x in sorted) ss += (x - r.MeanMs) * (x - r.MeanMs);
                    r.SdMs = sorted.Count > 1 ? Math.Sqrt(ss / (sorted.Count - 1)) : double.NaN;
                }
                results[k] = r;
            }
            G0UnitResult e = results[EmptyIndex];
            for (int k = 0; k < Kernels.Length; k++)
            {
                if (k == EmptyIndex) continue;
                results[k].NsPerSample = NsPerSample(results[k].MeanMs, e.MeanMs, res.Pixels);
                results[k].NsPerSampleMedian = NsPerSample(results[k].MedianMs, e.MedianMs, res.Pixels);
            }
            return results;
        }

        // The q-quantile of a sorted list (nearest rank, as the player's ms_p99 rows).
        internal static double Quantile(List<double> sorted, double q)
        {
            if (sorted.Count == 0) return double.NaN;
            int i = (int)Math.Floor(q * sorted.Count);
            return sorted[Math.Max(0, Math.Min(sorted.Count - 1, i))];
        }

        // The fewest frames over the kernels that ran.
        internal static int MinFrames(G0UnitResult[] results, bool[] active)
        {
            int m = int.MaxValue;
            for (int k = 0; k < results.Length; k++)
                if (active[k]) m = Math.Min(m, results[k].Frames);
            return m == int.MaxValue ? 0 : m;
        }

        // The row name of a kernel's quantity at a pixel count: <prefix><id>.<WxH>.<what>.
        internal static string Row(string prefix, int kernel, G0UnitResolution res, string what)
        {
            return prefix + Ids[kernel] + "." + res.Label + "." + what;
        }

        // One line of a kernel's result for the log.
        internal static string Line(G0UnitResult r, G0UnitResolution res, int kernel)
        {
            var c = CultureInfo.InvariantCulture;
            return res.Label + " " + r.Id.PadRight(8) + " frames " + r.Frames + "  mean " + r.MeanMs.ToString("0.0000", c) + " ms  median "
                   + r.MedianMs.ToString("0.0000", c) + " ms  ns/sample " + r.NsPerSample.ToString("0.00000", c) + " (median "
                   + r.NsPerSampleMedian.ToString("0.00000", c) + ")  plan " + PlanNs[kernel].ToString("0.0000", c) + "  field query "
                   + FieldQueryNs.ToString("0.00", c);
        }
    }
}
