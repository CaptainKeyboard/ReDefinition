using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // ITEM 4, STEP 2's CPU half (konzepte/4.md section 3 "REFILL BY MOTION" and "after a cut"): which texel regions of which clipmap level the fill shader
    // refills this frame. Pure (no Unity type; the shader dispatch reads the list). The levels are world-anchored ring buffers (SunMapMath), so:
    //  - a focus that moved exposes strips along u and v: only those are filled (the rest keeps its content);
    //  - a filled level ages: it is refilled when the clouds' carry since its fill, v_max x dt on the sky clock, passes a quarter texel, or its age passes
    //    the level's A_k (2 s at level 0, doubling a level, at most 10 s: life and fades);
    //  - after a cut every level is invalid and is filled coarse to fine; a level is readable only once valid.
    // Whole-level fills (after a cut, by motion or age) go in bands of rows within the texel budget, over as many frames as it takes: a level being
    // refilled keeps its older content readable meanwhile; one being filled after a cut is not readable until its last band. The strips go first.
    // A region is a rectangle of whole texels in the level's ring coordinates, inside 0..N on both axes (wrapping strips come split in two).
    internal sealed class SunMapSchedule
    {
        internal struct Region
        {
            internal int Level, X, Y, W, H;
            internal int Texels { get { return W * H; } }
        }

        private readonly int levels;
        private readonly long[] lastGu, lastGv;      // the focus texel (global, unwrapped) of each level at its last fill
        private readonly double[] filledAt;          // the sky clock at the start of the level's last whole fill (seconds)
        private readonly double[] carryM;            // the clouds' carry since then (metres)
        private readonly bool[] valid;
        private readonly int[] bandRow;              // the next row of a whole fill in progress (-1: none)

        internal SunMapSchedule(int levels)
        {
            this.levels = levels;
            lastGu = new long[levels]; lastGv = new long[levels];
            filledAt = new double[levels]; carryM = new double[levels];
            valid = new bool[levels];
            bandRow = new int[levels];
            for (int k = 0; k < levels; k++) bandRow[k] = -1;
        }

        internal int Levels { get { return levels; } }

        internal bool Valid(int level) { return level >= 0 && level < levels && valid[level]; }

        // The bits of the readable levels (the shader's _SunMapValid).
        internal int ValidBits()
        {
            int b = 0;
            for (int k = 0; k < levels; k++) if (valid[k]) b |= 1 << k;
            return b;
        }

        // The age limit A_k of a level (s).
        internal static double AgeLimitS(int level) { return Math.Min(10.0, 2.0 * Math.Pow(2.0, level)); }

        // Every level invalid (a load, a vessel switch, a body change, a jump of the sky clock, a new anchor).
        internal void Cut()
        {
            for (int k = 0; k < levels; k++) { valid[k] = false; bandRow[k] = -1; }
        }

        // The regions to fill this frame for a focus (sun space, m), the sky clock's seconds since the last frame (dt) and its now, the fastest cloud
        // speed v_max (m/s) and a texel budget. Returns the regions in the order they are to be filled.
        internal List<Region> Plan(double focusU, double focusV, double nowS, double dtS, double vMaxMs, int texelBudget)
        {
            var list = new List<Region>();
            int n = SunMapMath.N;
            int budget = texelBudget;
            // 1. the strips a moved focus exposed on the readable levels (small, always taken), and the start of a whole fill by motion or age
            for (int k = 0; k < levels; k++)
            {
                double t = SunMapMath.LevelTexelM(k);
                long gu = (long)Math.Floor(focusU / t), gv = (long)Math.Floor(focusV / t);
                if (!valid[k])
                {
                    // invalid and not yet begun: begin (the bands below fill it, coarse to fine)
                    if (bandRow[k] < 0) { bandRow[k] = 0; filledAt[k] = nowS; carryM[k] = 0.0; lastGu[k] = gu; lastGv[k] = gv; }
                    continue;
                }
                carryM[k] += vMaxMs * Math.Max(dtS, 0.0);
                long du = gu - lastGu[k], dv = gv - lastGv[k];
                if (Math.Abs(du) >= n || Math.Abs(dv) >= n)
                {
                    // the focus jumped past the level: it holds nothing of the new place
                    valid[k] = false; bandRow[k] = 0; filledAt[k] = nowS; carryM[k] = 0.0; lastGu[k] = gu; lastGv[k] = gv;
                    continue;
                }
                if (du != 0) { budget -= AddStrip(list, k, true, du > 0 ? lastGu[k] + n / 2 : gu - n / 2, (int)Math.Abs(du)); }
                if (dv != 0) { budget -= AddStrip(list, k, false, dv > 0 ? lastGv[k] + n / 2 : gv - n / 2, (int)Math.Abs(dv)); }
                lastGu[k] = gu; lastGv[k] = gv;
                if (bandRow[k] < 0 && (carryM[k] > 0.25 * t || nowS - filledAt[k] > AgeLimitS(k)))
                {
                    bandRow[k] = 0; filledAt[k] = nowS; carryM[k] = 0.0;
                }
            }
            // 2. the whole fills in bands: the invalid levels first, coarse to fine (the coarse one is readable soonest), then the refills, fine to coarse
            for (int pass = 0; pass < 2 && budget > 0; pass++)
            {
                for (int i = 0; i < levels && budget > 0; i++)
                {
                    int k = pass == 0 ? levels - 1 - i : i;
                    if (bandRow[k] < 0 || valid[k] == (pass == 0)) continue;
                    int rows = Math.Max(1, budget / n);
                    int h = Math.Min(rows, n - bandRow[k]);
                    list.Add(new Region { Level = k, X = 0, Y = bandRow[k], W = n, H = h });
                    budget -= n * h;
                    bandRow[k] += h;
                    if (bandRow[k] >= n) { bandRow[k] = -1; valid[k] = true; }
                }
            }
            return list;
        }

        // A strip of width w texels from global texel 'from' (columns when alongU, else rows), split where it wraps the ring. Returns its texels.
        private static int AddStrip(List<Region> list, int k, bool alongU, long from, int w)
        {
            int n = SunMapMath.N;
            int start = Ring(from);
            int first = Math.Min(w, n - start);
            if (alongU) list.Add(new Region { Level = k, X = start, Y = 0, W = first, H = n });
            else list.Add(new Region { Level = k, X = 0, Y = start, W = n, H = first });
            if (first < w)
            {
                if (alongU) list.Add(new Region { Level = k, X = 0, Y = 0, W = w - first, H = n });
                else list.Add(new Region { Level = k, X = 0, Y = 0, W = n, H = w - first });
            }
            return w * n;
        }

        private static int Ring(long g) { int n = SunMapMath.N; return (int)(((g % n) + n) % n); }
    }
}
