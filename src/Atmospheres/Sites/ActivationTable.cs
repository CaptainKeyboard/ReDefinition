using System;

namespace ReDefinition.Atmospheres.Sites
{
    // The q table of a site genus (P3-v4 2.4 ONE COVER MECHANISM): projected cover c -> activation probability q, such that a site with rank
    // u is active when u < q(c) and the union of the active sites covers c of the area. Computed by Monte Carlo on the genus' own site
    // population (sizes, kernels, union), once per population at load (P3-v4 6 "load-time tables (q, ...)").
    //
    // Method: at each sample point the smallest rank of the sites whose projection contains it is u_min (2 when none does); the point is
    // covered at q exactly when u_min < q. The covered fraction f(q) over the sample is the empirical distribution of u_min, so one pass
    // gives the whole curve and q(c) is its c-quantile. The population is scale-free (every length in lattice units), so one table serves
    // W-h and W-v. Life cycles (births, deaths, P3-v4 2.6) are not in S0's stub population; P16/WP7 add them and the table is rebuilt on
    // that population.
    internal sealed class ActivationTable
    {
        // Table nodes at c = i / Steps.
        internal const int Steps = 64;

        // q at c = i / Steps (1 above MaxCover).
        internal readonly float[] Q;
        // Covered fraction with every site active.
        internal readonly float MaxCover;
        internal readonly int SamplePoints;

        private ActivationTable(float[] q, float maxCover, int samplePoints)
        {
            Q = q;
            MaxCover = maxCover;
            SamplePoints = samplePoints;
        }

        // Activation probability for a projected cover c (linear between the nodes).
        internal float Probability(float c)
        {
            if (!(c > 0f))
                return 0f;
            if (c >= 1f)
                return Q[Steps];
            float x = c * Steps;
            int i = Math.Min((int)x, Steps - 1);
            float f = x - i;
            return Q[i] + f * (Q[i + 1] - Q[i]);
        }

        // Builds the table on cellsPerSide^2 lattice cells with pointsPerSide^2 stratified points per cell (positions by hash).
        internal static ActivationTable Build(CumulusPopulation population, uint seed, uint group, int cellsPerSide, int pointsPerSide)
        {
            int n = cellsPerSide * cellsPerSide * pointsPerSide * pointsPerSide;
            var uMin = new float[n];
            float reach = population.MaxUnitSemiAxis;
            int idx = 0;
            for (int cy = 0; cy < cellsPerSide; cy++)
            {
                for (int cx = 0; cx < cellsPerSide; cx++)
                {
                    uint key = SiteHash.Cell(seed ^ 0x5bd1e995U, group, 0xffffffffU, cx, cy);
                    for (int py = 0; py < pointsPerSide; py++)
                    {
                        for (int px = 0; px < pointsPerSide; px++)
                        {
                            uint k = (uint)(py * pointsPerSide + px) * 2U;
                            float x = cx + (px + SiteHash.Uniform(key, k)) / pointsPerSide;
                            float y = cy + (py + SiteHash.Uniform(key, k + 1U)) / pointsPerSide;
                            uMin[idx++] = SmallestCoveringRank(population, seed, group, x, y, reach);
                        }
                    }
                }
            }
            Array.Sort(uMin);
            int covered = 0;
            while (covered < n && uMin[covered] < 1.5f)
                covered++;
            float maxCover = covered / (float)n;
            var q = new float[Steps + 1];
            for (int i = 1; i <= Steps; i++)
            {
                double c = i / (double)Steps;
                int k = (int)Math.Ceiling(c * n);
                if (k > covered)
                {
                    q[i] = 1f;
                    continue;
                }
                // f(q) = k / n for q between the k-th and the (k+1)-th smallest u_min: the midpoint.
                float below = uMin[k - 1];
                float above = k < covered ? uMin[k] : 1f;
                q[i] = 0.5f * (below + above);
            }
            return new ActivationTable(q, maxCover, n);
        }

        private static float SmallestCoveringRank(CumulusPopulation population, uint seed, uint group, float x, float y, float reach)
        {
            float best = 2f;
            // A site of cell ix has its centre in [ix, ix + 1): cells below floor(x - reach) cannot reach x (exact scan range).
            int x0 = (int)Math.Floor(x - reach), x1 = (int)Math.Floor(x + reach);
            int y0 = (int)Math.Floor(y - reach), y1 = (int)Math.Floor(y + reach);
            for (int iy = y0; iy <= y1; iy++)
            {
                for (int ix = x0; ix <= x1; ix++)
                {
                    uint key = SiteHash.Cell(seed, group, 0, ix, iy);
                    UnitSite u = CumulusPopulation.Head(key, ix, iy);
                    if (u.Rank >= best)
                        continue;
                    population.Complete(key, ref u);
                    float major, minor;
                    population.UnitSemiAxes(u, out major, out minor);
                    float c = (float)Math.Cos(u.Theta), s = (float)Math.Sin(u.Theta);
                    if (CumulusSiteKernel.EllipseRadius2(x - u.X, y - u.Y, c, s, major, minor) < 1f)
                        best = u.Rank;
                }
            }
            return best;
        }
    }
}
