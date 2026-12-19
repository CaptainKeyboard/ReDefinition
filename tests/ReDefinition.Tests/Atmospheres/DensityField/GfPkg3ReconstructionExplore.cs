using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField.Host;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // GF-PKG-3 item 1 CAUSE EXPLORE (no bar; numbers for the cause): k20b 20261219-035147 V8 at 5 000 km realises .286 of a drawable .416
    // over the disc (beyond the chart .223 / .264 of .424 / .539) with cloud edges in 3 px steps, while the CPU twin's nadir column alpha
    // (GfPkg2FarCoverExplore) realises 0.9-1.0 x the cover at every footprint up to 16 km. So the loss is after the march's column. This
    // is a CPU replica of the game's Accumulate (ReDefinitionAtmospheresFieldMarch.compute, static camera, far footprint: the presence
    // term 0, so no rejection): the cell-3 lattice in FieldHostFrame.SlotOrder with the Halton jitter, the 3 x 3 lattice min / max box
    // clamp of the history, new-sample weight FieldHostFrame.NewWeight, unmarched pixels keep the clamped history. The truth is a binary
    // cloud field (alpha 0.9 where a smoothed value noise exceeds its 60 % quantile, cover .4) at feature scales from 2 to 48 px. Rows: the
    // truth's area mean, the accumulated mean with the box clamp (the product) and without it, after 90 frames (mean of the last 9).
    [TestClass]
    public class GfPkg3ReconstructionExplore
    {
        private const int W = 240, H = 240, Frames = 90;

        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        private sealed class Truth
        {
            private readonly double[,] grid;
            private readonly double scale, thr;
            private readonly int g;

            internal Truth(double scalePx, int seed)
            {
                scale = scalePx;
                g = (int)Math.Ceiling(Math.Max(W, H) / scalePx) + 3;
                grid = new double[g, g];
                var r = new Random(seed);
                for (int i = 0; i < g; i++)
                    for (int j = 0; j < g; j++) grid[i, j] = r.NextDouble();
                // the 60 % quantile of the smoothed noise: cover .4
                var v = new double[W * H];
                for (int y = 0; y < H; y++)
                    for (int x = 0; x < W; x++) v[y * W + x] = Noise(x + 0.5, y + 0.5);
                Array.Sort(v);
                thr = v[(int)(0.6 * v.Length)];
            }

            private double Noise(double x, double y)
            {
                double u = x / scale + 1.0, w = y / scale + 1.0;
                int i = (int)Math.Floor(u), j = (int)Math.Floor(w);
                double fu = u - i, fw = w - j;
                fu = fu * fu * (3.0 - 2.0 * fu);
                fw = fw * fw * (3.0 - 2.0 * fw);
                double a = grid[i, j] * (1.0 - fu) + grid[i + 1, j] * fu, b = grid[i, j + 1] * (1.0 - fu) + grid[i + 1, j + 1] * fu;
                return a * (1.0 - fw) + b * fw;
            }

            internal double Alpha(double x, double y)
            {
                return Noise(x, y) > thr ? 0.9 : 0.0;
            }
        }

        // the game's Accumulate for one frame (static camera: the history read at the pixel centre is the texel itself)
        private static void Accumulate(double[,] lat, int slot, double[,] hist, double[,] acc, bool clampOn, bool history)
        {
            const int n = FieldHostFrame.Cell;
            for (int py = 0; py < H; py++)
                for (int px = 0; px < W; px++)
                {
                    int rx = ((px - slot % n) % n + n) % n, ry = ((py - slot / n) % n + n) % n;
                    bool marched = rx == 0 && ry == 0;
                    int bx = px - rx, by = py - ry;
                    int mx = bx + (rx * 2 > n ? n : 0), my = by + (ry * 2 > n ? n : 0);
                    double lo = 1e30, hi = -1e30;
                    int cnt = 0;
                    for (int dy = -1; dy <= 1; dy++)
                        for (int dx = -1; dx <= 1; dx++)
                        {
                            int qx = mx + dx * n, qy = my + dy * n;
                            if (qx < 0 || qy < 0 || qx >= W || qy >= H) continue;
                            double v = lat[qx, qy];
                            lo = Math.Min(lo, v);
                            hi = Math.Max(hi, v);
                            cnt++;
                        }
                    double cur = marched ? lat[px, py] : 0.0;
                    double fresh = cur;
                    if (!marched)
                    {
                        double fx = rx / (double)n, fy = ry / (double)n, s = 0.0, ws = 0.0;
                        for (int k = 0; k < 4; k++)
                        {
                            int ox = k & 1, oy = k >> 1;
                            int qx = bx + ox * n, qy = by + oy * n;
                            if (qx < 0 || qy < 0 || qx >= W || qy >= H) continue;
                            double wq = (ox == 1 ? fx : 1.0 - fx) * (oy == 1 ? fy : 1.0 - fy) + 1e-4;
                            s += wq * lat[qx, qy];
                            ws += wq;
                        }
                        fresh = ws > 0.0 ? s / ws : 0.0;
                    }
                    double o = fresh;
                    if (history && cnt > 0)
                    {
                        double h = hist[px, py];
                        if (clampOn) h = Math.Min(Math.Max(h, lo), hi);
                        o = marched ? h + (cur - h) * FieldHostFrame.NewWeight : h;
                    }
                    acc[px, py] = o;
                }
        }

        private static double Halton(int i, int b)
        {
            double f = 1.0, r = 0.0;
            while (i > 0)
            {
                f /= b;
                r += f * (i % b);
                i /= b;
            }
            return r;
        }

        private static double Run(Truth t, bool clampOn)
        {
            var lat = new double[W, H];
            var a = new double[W, H];
            var b = new double[W, H];
            double tail = 0.0;
            for (int k = 0; k < Frames; k++)
            {
                int slot = FieldHostFrame.SlotOrder[k % 9];
                int slice = k % ReDefinition.Atmospheres.CloudRender.SpatioTemporalBlueNoise.DefaultSlices;
                double jx = Halton(slice + 1, 2) - 0.5, jy = Halton(slice + 1, 3) - 0.5;
                for (int y = slot / 3; y < H; y += 3)
                    for (int x = slot % 3; x < W; x += 3) lat[x, y] = t.Alpha(x + 0.5 + jx, y + 0.5 + jy);
                Accumulate(lat, slot, a, b, clampOn, k > 0);
                double[,] sw = a;
                a = b;
                b = sw;
                if (k >= Frames - 9)
                {
                    double s = 0.0;
                    for (int y = 0; y < H; y++)
                        for (int x = 0; x < W; x++) s += a[x, y];
                    tail += s / (W * H) / 9.0;
                }
            }
            return tail;
        }

        // THE GAME'S STEP RULE ON THE TWIN'S COLUMN: FieldColumnUnion.MarchAlpha with the game host's march settings
        // (FieldHostFrame.ProductSettings at Medium; h_cell = the region's [base, top] / MarchSettings.VerticalCells as MarchConstants.Build)
        // and the GPU's per-pixel xi (uniform), against the twin's own rule (h_cell 250 m, xi 0.5), nadir, at V8's footprints
        [TestMethod]
        [TestCategory("Explore")]
        public void ExploreColumnAlphaUnderTheGameStepRule()
        {
            ReDefinition.Atmospheres.DensityField.DensityFieldSlice f = DensityFieldSliceTests.Field;
            float bottom = float.MaxValue, top = float.MinValue;
            foreach (ReDefinition.Atmospheres.DensityField.FieldType t in f.Types)
            {
                bottom = Math.Min(bottom, t.BaseM);
                top = Math.Max(top, t.TopM);
                Console.WriteLine(t.Name + " base " + t.BaseM + " top " + t.TopM);
            }
            ReDefinition.Atmospheres.CloudRender.MarchSettings ms = FieldHostFrame.ProductSettings(FieldHostFrame.TierMedium);
            float hCell = (top - bottom) / ms.VerticalCells;
            var game = new ReDefinition.Atmospheres.DensityField.FieldColumnUnion.Rule
            {
                AlphaMax = ms.AlphaMax, CStep = ms.CStep, MinStepM = ms.MinStepM, ClearFloorM = ms.ClearFloorM, NMax = ms.NMax, TMin = ms.TMin,
                Requeries = (int)ms.Requeries, HCellM = hCell,
            };
            var twin = new ReDefinition.Atmospheres.DensityField.FieldColumnUnion.Rule();
            Console.WriteLine("game h_cell " + hCell + " m, clear floor " + ms.ClearFloorM + " m, N_max " + ms.NMax);
            float[] before = f.ForcedCover;
            bool mapBefore = f.UseCoverMap;
            try
            {
                f.UseCoverMap = false;
                foreach (ReDefinition.Atmospheres.DensityField.FieldType t in f.Types)
                    foreach (float cover in new[] { 0.3f, 0.6f, 0.9f })
                    {
                        f.ForcedCover = new float[f.Types.Length];
                        f.ForcedCover[t.Index] = cover;
                        foreach (float w in new[] { 256f, 2048f, 6000f })
                        {
                            var r = new Random(5 + (int)w + 100 * t.Index);
                            double aTwin = 0.0, aGame = 0.0, aGameMid = 0.0;
                            const int n = 200;
                            for (int i = 0; i < n; i++)
                            {
                                int used;
                                float x = (float)(r.NextDouble() * f.SampleDomainM), y = (float)(r.NextDouble() * f.SampleDomainM);
                                aTwin += ReDefinition.Atmospheres.DensityField.FieldColumnUnion.MarchAlpha(f, x, y, w, twin, out used);
                                aGameMid += ReDefinition.Atmospheres.DensityField.FieldColumnUnion.MarchAlpha(f, x, y, w, game, out used);
                                aGame += ReDefinition.Atmospheres.DensityField.FieldColumnUnion.MarchAlpha(f, x, y, w, game, out used, null, (float)r.NextDouble());
                            }
                            Console.WriteLine(t.Name + " cover " + F(cover) + " w " + w + ": twin rule " + F(aTwin / n) + ", game rule xi .5 " + F(aGameMid / n)
                                              + ", game rule xi uniform " + F(aGame / n));
                        }
                    }
            }
            finally
            {
                f.ForcedCover = before;
                f.UseCoverMap = mapBefore;
            }
        }

        [TestMethod]
        [TestCategory("Explore")]
        public void ExploreLatticeBoxClampAgainstTruthMean()
        {
            foreach (double scale in new[] { 2.0, 4.0, 8.0, 16.0, 48.0 })
            {
                var t = new Truth(scale, 11 + (int)scale);
                double truth = 0.0;
                for (int y = 0; y < H; y++)
                    for (int x = 0; x < W; x++)
                        for (int s = 0; s < 16; s++) truth += t.Alpha(x + (s % 4 + 0.5) / 4.0, y + (s / 4 + 0.5) / 4.0);
                truth /= W * H * 16.0;
                double clamped = Run(t, true), open = Run(t, false);
                Console.WriteLine("scale " + scale.ToString("0", CultureInfo.InvariantCulture) + " px: truth " + F(truth) + ", box clamp " + F(clamped)
                                  + " (" + F(clamped / truth) + "), no clamp " + F(open) + " (" + F(open / truth) + ")");
            }
        }
    }
}
