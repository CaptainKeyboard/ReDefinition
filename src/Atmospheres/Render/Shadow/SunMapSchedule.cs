using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres
{
    // ITEM 4, STEP 2's CPU half (konzepte/4.md section 3 "REFILL BY MOTION" and "after a cut"): which texel regions of which clipmap level the fill shader
    // refills this frame. Pure (no Unity type; the shader dispatch reads the list). The levels are world-anchored ring buffers (SunMapMath), so:
    //  - a focus that moved exposes strips along u and v: only those are filled (the rest keeps its content);
    //  - a filled region ages: it is refilled when the clouds' carry since its fill, v_max x dt on the sky clock, passes a quarter texel, or its age passes
    //    the level's A_k (2 s at level 0, doubling a level, at most 10 s: life and fades);
    //  - after a cut every level is invalid and is filled coarse to fine within a texel budget per frame; a level is readable only once valid.
    // A region is a rectangle of whole texels in the level's ring coordinates (it may wrap: the dispatch splits it).
    internal sealed class SunMapSchedule
    {
        internal struct Region
        {
            internal int Level, X, Y, W, H;
            internal int Texels { get { return W * H; } }
        }

        private readonly int levels;
        private readonly long[] lastGu, lastGv;      // the focus texel (global, unwrapped) of each level at its last fill
        private readonly double[] filledAt;          // the sky clock at the level's last full refill (seconds)
        private readonly double[] carryM;            // the clouds' carry since the level's last full refill (metres)
        private readonly bool[] valid;
        private int cutCursor;                       // the next level to fill after a cut (coarse to fine)

        internal SunMapSchedule(int levels)
        {
            this.levels = levels;
            lastGu = new long[levels]; lastGv = new long[levels];
            filledAt = new double[levels]; carryM = new double[levels];
            valid = new bool[levels];
            cutCursor = levels - 1;
        }

        internal bool Valid(int level) { return level >= 0 && level < levels && valid[level]; }

        // The age limit A_k of a level (s).
        internal static double AgeLimitS(int level) { return Math.Min(10.0, 2.0 * Math.Pow(2.0, level)); }

        // Every level invalid (a load, a vessel switch, a body change, a jump of the sky clock).
        internal void Cut()
        {
            for (int k = 0; k < levels; k++) valid[k] = false;
            cutCursor = levels - 1;
        }

        // The regions to fill this frame for a focus (sun space, m), the sky clock's seconds since the last frame (dt) and its now, the fastest cloud
        // speed v_max (m/s) and a texel budget. Returns the regions in the order they are to be filled.
        internal List<Region> Plan(double focusU, double focusV, double nowS, double dtS, double vMaxMs, int texelBudget)
        {
            var list = new List<Region>();
            int budget = texelBudget;
            int n = SunMapMath.N;
            // after a cut: whole levels, coarse to fine, as far as the budget reaches (a level larger than the budget is filled in bands over frames)
            while (cutCursor >= 0 && !valid[cutCursor] && budget > 0)
            {
                int k = cutCursor;
                int rows = Math.Min(n, Math.Max(1, budget / n));
                int done = (int)Math.Min(n, Math.Max(0, carryM[k]));   // rows already filled of this level after the cut (kept in carryM while invalid)
                int h = Math.Min(rows, n - done);
                list.Add(new Region { Level = k, X = 0, Y = done, W = n, H = h });
                budget -= n * h;
                done += h;
                if (done >= n)
                {
                    valid[k] = true; filledAt[k] = nowS; carryM[k] = 0.0;
                    Anchor(k, focusU, focusV);
                    cutCursor--;
                }
                else
                {
                    carryM[k] = done;
                    break;
                }
            }
            for (int k = 0; k < levels && budget > 0; k++)
            {
                if (!valid[k]) continue;
                double t = SunMapMath.LevelTexelM(k);
                carryM[k] += vMaxMs * Math.Max(dtS, 0.0);
                // the clouds moved a quarter texel, or the level is older than its limit: the whole level again
                if (carryM[k] > 0.25 * t || nowS - filledAt[k] > AgeLimitS(k))
                {
                    list.Add(new Region { Level = k, X = 0, Y = 0, W = n, H = n });
                    budget -= n * n;
                    filledAt[k] = nowS; carryM[k] = 0.0;
                    Anchor(k, focusU, focusV);
                    continue;
                }
                // the focus moved: the newly exposed strips (columns along u, rows along v), in ring coordinates
                long gu = (long)Math.Floor(focusU / t), gv = (long)Math.Floor(focusV / t);
                long du = gu - lastGu[k], dv = gv - lastGv[k];
                if (Math.Abs(du) >= n || Math.Abs(dv) >= n)
                {
                    list.Add(new Region { Level = k, X = 0, Y = 0, W = n, H = n });
                    budget -= n * n;
                    filledAt[k] = nowS; carryM[k] = 0.0;
                    Anchor(k, focusU, focusV);
                    continue;
                }
                if (du != 0)
                {
                    long edge = du > 0 ? lastGu[k] + n / 2 : gu - n / 2;
                    int x = Ring(edge);
                    list.Add(new Region { Level = k, X = x, Y = 0, W = (int)Math.Abs(du), H = n });
                    budget -= (int)Math.Abs(du) * n;
                }
                if (dv != 0)
                {
                    long edge = dv > 0 ? lastGv[k] + n / 2 : gv - n / 2;
                    int y = Ring(edge);
                    list.Add(new Region { Level = k, X = 0, Y = y, W = n, H = (int)Math.Abs(dv) });
                    budget -= (int)Math.Abs(dv) * n;
                }
                lastGu[k] = gu; lastGv[k] = gv;
            }
            return list;
        }

        private void Anchor(int k, double focusU, double focusV)
        {
            double t = SunMapMath.LevelTexelM(k);
            lastGu[k] = (long)Math.Floor(focusU / t);
            lastGv[k] = (long)Math.Floor(focusV / t);
        }

        private static int Ring(long g) { int n = SunMapMath.N; return (int)(((g % n) + n) % n); }
    }
}
