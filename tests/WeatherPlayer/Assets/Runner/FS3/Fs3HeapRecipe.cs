using System;
using System.Collections.Generic;
using ReDefinition.Atmospheres.DensityField;

namespace ReDefinition.WeatherPlayer.Fs3
{
    // FROZEN FS3 COPY (player-only, for the reproducible scene fs3-field): src/Atmospheres/DensityField/HeapRecipe.cs as of the FS3 run
    // (run 2, player build 2026-12-05 19:28, run 19:31-19:48), recovered from the session's edit history; only the
    // namespace changed (FS4 had not changed the file at the freeze); the product code is the src file.
    //
    // FS1's PRIMARY Cu heap channel (replaces the jittered dome lattice of CellularNoise.Dome2D as the primary recipe; Dome2D stays as the
    // comparison cell). Still ONE baked 2D texture channel of the one field: dome values from hashed feature points, evaluated once per
    // texel at bake time; nothing is listed or kept per heap (D-FIELD-1).
    //
    // What makes it realistic (each a number below, sourced where marked):
    // - SIZES from a size distribution: number density n(D) ~ D^-BetaSmall below a scale break, D^-BetaLarge above it (reference metres,
    //   divided by s_h by the width rule like every single-cloud width); octaves of factor-2 diameter bins [D, 2D], each on its own hash
    //   lattice, fine enough that a cell holds a point with probability <= MaxPresence (sparse: near-Poisson, not a jittered grid), so the
    //   per-octave point count follows the distribution (many small, few large). The absolute density is set so the domes cover
    //   AreaFraction of the plane before overlap.
    // - CLUSTERING and gaps: the presence probability of every point is multiplied by M(x) = exp(ClusterSigma g(x)) / mean, g a sum of
    //   periodic gradient noises with wavelengths 6144 .. 192 m and a red power-law weighting (Claude; FS2), so heaps gather in clusters
    //   and clusters of clusters and leave gaps instead of one per cell.
    // - OUTLINES: the distance to a feature point is taken through a bake-time domain warp of amplitude WarpFraction x D at wavelength
    //   2 D (per octave), so outlines are not circles.
    // - HEIGHT tied to size: dome height rho = D / D_max, so small heaps die low under the rising threshold of the height profile.
    // Dome shape (FS3): rho (1 - u^2) inside (paraboloid; Dome2D's sqrt(1 - u^2) until FS2), a falling skirt outside (merging at high cover).
    internal sealed class HeapRecipe
    {
        // Size distribution (reference metres). Values set from the sources in FS1-REPORT section 8 (verified there); see Standard.
        internal double BetaSmall, BetaLarge, BreakRefM, MaxRefM;
        // Smallest dome diameter on the body (m): two tile-A texels (smaller heaps are not resolved by tile A; tile B's detail carries them).
        internal double MinBodyM;
        internal double AreaFraction = 0.36;
        internal double ClusterSigma = 0.9;
        internal double WarpFraction = 0.3;
        // Largest mean presence per hash cell (Claude): 0.25 keeps an octave's points near a Poisson process.
        internal double MaxPresence = 0.25;
        internal string Source = "";

        // Printed by the bake: per octave diameter bin (body m), cell (m), points per tile, presence probability (mean).
        internal readonly List<string> Log = new List<string>();

        internal static HeapRecipe Standard(double sh)
        {
            // De Vera et al. 2024 (ACP 24, 5603-5623; ASTER 15 m, 170 scenes, tropical W Pacific; Sect. 4.1, read 2026-12-05): n(D) ~ D^-lambda
            // with D the area-equivalent diameter; double line fit lambda1 1.95 below, lambda2 3.27 above a break at Dc = 0.6 km, fitted
            // for D < 7 km; cover peaks at D = 400-500 m. The same source gives the stub's Cu base and typical size (P03). Agreeing: Neggers
            // et al. 2003 (JAS 60, 1060-1074, LES) b = -1.70 below a break of 0.4-1.25 km, b < -2 above. MaxRefM 4 km (Claude, inside the
            // fit range); the smallest resolved heap 24 m on the body = 255 m reference (two tile-A texels).
            return new HeapRecipe
            {
                BetaSmall = 1.95, BetaLarge = 3.27, BreakRefM = 600.0, MaxRefM = 4000.0, MinBodyM = 24.0,
                Source = "De Vera et al. 2024 Sect. 4.1 double fit (1.95 / 3.27, break 0.6 km)",
            };
        }

        // n(D) per m^2 per m of diameter, up to a constant: continuous at the break.
        internal double Shape(double dRef)
        {
            return dRef <= BreakRefM ? Math.Pow(dRef / BreakRefM, -BetaSmall) : Math.Pow(dRef / BreakRefM, -BetaLarge);
        }

        // The baked 2D channel (size^2, x fastest) of a periodic tile of side periodM; sh = the sheet's horizontal width divisor.
        internal float[] Bake(int size, float periodM, double sh, uint seed)
        {
            Log.Clear();
            double texel = periodM / size;
            double dMaxBody = MaxRefM / sh;
            // octave bins [d, 2d] from MinBodyM while d < dMaxBody; cell 4 d must divide the tile
            var bins = new List<double>();
            for (double d = MinBodyM; d < dMaxBody; d *= 2.0)
                bins.Add(d);
            // relative counts and areas per bin (numerical integral over the bin in reference metres)
            var count = new double[bins.Count];
            var area = new double[bins.Count];
            double areaSum = 0;
            for (int k = 0; k < bins.Count; k++)
            {
                const int n = 64;
                for (int i = 0; i < n; i++)
                {
                    double dBody = bins[k] * Math.Pow(2.0, (i + 0.5) / n);
                    double dd = bins[k] * (Math.Pow(2.0, (i + 1.0) / n) - Math.Pow(2.0, (double)i / n));
                    double dens = Shape(dBody * sh) * dd;
                    if (dBody > dMaxBody) dens = 0;
                    count[k] += dens;
                    area[k] += dens * Math.PI / 4.0 * dBody * dBody;
                }
                areaSum += area[k];
            }
            double scale = AreaFraction / Math.Max(areaSum, 1e-30);

            // clustering modulation M on the texel grid (mean 1)
            // five lattices 2, 3, 4, 6, 8 per tile (768, 512, 384, 256, 192 m) so the organisation has a continuous spectrum, not one wavelength
            // (FS2: the lattice counts follow the wavelengths, so on a 49 km texture they are 64-256 cells, not divisors of a short tile)
            // FS2: octaves 6144 .. 192 m with weights (lambda / 768)^0.5 (a red, power-law spectrum: no bump at one cluster scale; FS2 CPU
            // gate measured a 1.65 peak with the five 192-768 m lattices on the 49 km texture)
            Func<double, int> cellsOf = lambda => Math.Max(2, (int)Math.Round(periodM / lambda));
            double[] lambdas = { 6144.0, 3072.0, 1536.0, 768.0, 384.0, 192.0 };
            float[] g = null;
            double wsum = 0;
            for (int k = 0; k < lambdas.Length; k++)
            {
                float wk = (float)Math.Sqrt(lambdas[k] / 768.0);
                wsum += wk * wk;
                float[] o = Perlin2D(size, cellsOf(lambdas[k]), seed + 101u + (uint)k);
                g = g == null ? CellularNoise.Add(new float[o.Length], o, wk) : Add(g, o, wk);
            }
            float norm = (float)(1.0 / Math.Sqrt(wsum));
            for (int i = 0; i < g.Length; i++)
                g[i] *= norm;
            var mod = new double[size * size];
            double mSum = 0;
            for (int i = 0; i < mod.Length; i++)
            {
                mod[i] = Math.Exp(ClusterSigma * g[i] / 0.5);
                mSum += mod[i];
            }
            for (int i = 0; i < mod.Length; i++)
                mod[i] *= mod.Length / mSum;

            var v = new float[size * size];
            for (int i = 0; i < v.Length; i++)
                v[i] = float.NegativeInfinity;
            for (int k = 0; k < bins.Count; k++)
            {
                double d0 = bins[k];
                // the octave's hash lattice: fine enough that a cell holds a point with mean probability <= MaxPresence (sparse, so the points
                // are close to a Poisson process and no lattice shows; a capped presence of 1 would be a jittered grid), never finer than
                // d0 / 2 (the 5 x 5 search then reaches the largest dome radius d0)
                double cellTarget = Math.Sqrt(MaxPresence / Math.Max(count[k] * scale, 1e-30));
                int cells = Math.Max(1, (int)Math.Ceiling(periodM / Math.Max(cellTarget, 0.5 * d0)));
                cells = Math.Min(cells, (int)Math.Floor(periodM / (0.5 * d0)));
                double cellM = periodM / cells;
                double pMean = count[k] * scale * cellM * cellM;
                Log.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture,
                    "octave D {0:0.#}-{1:0.#} m (ref {2:0}-{3:0} m): cell {4:0.#} m, {5} cells/tile, mean presence {6:0.###}{7}", d0, 2 * d0, d0 * sh,
                    2 * d0 * sh, cellM, cells * cells, pMean, pMean > 1 ? " (CAPPED at 1 per cell)" : ""));
                // per-octave warp (wavelength ~2 d0) as two periodic gradient noises
                int warpCells = Math.Max(2, (int)Math.Round(periodM / (2.0 * d0)));
                while (warpCells > 2 && size % warpCells != 0) warpCells--;
                float[] wxN = Perlin2D(size, warpCells, seed + 200u + (uint)k), wyN = Perlin2D(size, warpCells, seed + 300u + (uint)k);
                double warpAmp = WarpFraction * d0 / texel;   // texels
                var px = new double[cells * cells];
                var py = new double[cells * cells];
                var rad = new double[cells * cells];
                var on = new bool[cells * cells];
                double cellTex = size / (double)cells;
                for (int j = 0; j < cells; j++)
                for (int i = 0; i < cells; i++)
                {
                    int c = j * cells + i;
                    px[c] = i + CellularNoise.Hash(seed + (uint)k * 7919u, i, j, 0, 0u);
                    py[c] = j + CellularNoise.Hash(seed + (uint)k * 7919u, i, j, 0, 1u);
                    int tx = Math.Min(size - 1, (int)(px[c] * cellTex)), ty = Math.Min(size - 1, (int)(py[c] * cellTex));
                    double p = pMean * mod[ty * size + tx];
                    on[c] = CellularNoise.Hash(seed + (uint)k * 7919u, i, j, 0, 2u) < p;
                    double dBody = d0 * Math.Pow(2.0, CellularNoise.Hash(seed + (uint)k * 7919u, i, j, 0, 3u));
                    rad[c] = 0.5 * dBody / texel / cellTex;   // radius in cell units
                }
                HeapTexture2D.ParallelRows(size, y =>
                {
                for (int x = 0; x < size; x++)
                {
                    int t = y * size + x;
                    double wxp = (x + 0.5 + warpAmp * wxN[t]) / cellTex, wyp = (y + 0.5 + warpAmp * wyN[t]) / cellTex;
                    int ci = (int)Math.Floor(wxp), cj = (int)Math.Floor(wyp);
                    float best = v[t];
                    for (int dj = -2; dj <= 2; dj++)
                    for (int di = -2; di <= 2; di++)
                    {
                        int ii = ci + di, jj = cj + dj;
                        int wi = ((ii % cells) + cells) % cells, wj = ((jj % cells) + cells) % cells;
                        int c = wj * cells + wi;
                        if (!on[c]) continue;
                        double qx = px[c] - wi + ii, qy = py[c] - wj + jj;
                        double dx = wxp - qx, dy = wyp - qy;
                        double u = Math.Sqrt(dx * dx + dy * dy) / rad[c];
                        double rho = 2.0 * rad[c] * cellTex * texel / dMaxBody;
                        // FS3 (FS2-CHECK 2a): a PARABOLOID dome 1 - u^2 (finite slope at the rim) instead of sqrt(1 - u^2), whose contour
                        // stayed at the rim up to near the top and then collapsed: vertical walls and flat tops
                        double s = u < 1.0 ? 1.0 - u * u : -(u - 1.0) * CellularNoise.Skirt;
                        best = Math.Max(best, (float)(rho * s));
                    }
                    v[t] = best;
                }
                });
            }
            // texels no dome reached within its 5 x 5 neighbourhood of every octave: the lowest skirt value seen elsewhere
            float floor = float.MaxValue;
            foreach (float x in v)
                if (!float.IsNegativeInfinity(x)) floor = Math.Min(floor, x);
            for (int i = 0; i < v.Length; i++)
                if (float.IsNegativeInfinity(v[i])) v[i] = floor;
            return v;
        }

        private static float[] Add(float[] a, float[] b, float w)
        {
            return CellularNoise.Add(a, b, w);
        }

        // Periodic 2D gradient noise (8 unit gradients, quintic fade), lattice period = cells; values roughly in [-0.7, 0.7].
        internal static float[] Perlin2D(int size, int cells, uint seed)
        {
            var v = new float[size * size];
            double cellTex = size / (double)cells;
            HeapTexture2D.ParallelRows(size, y =>
            {
            for (int x = 0; x < size; x++)
            {
                double gx = (x + 0.5) / cellTex, gy = (y + 0.5) / cellTex;
                int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
                double tx = gx - i0, ty = gy - j0;
                double sum = 0;
                for (int dj = 0; dj < 2; dj++)
                for (int di = 0; di < 2; di++)
                {
                    int ii = ((i0 + di) % cells + cells) % cells, jj = ((j0 + dj) % cells + cells) % cells;
                    double a = 2.0 * Math.PI * ((int)(CellularNoise.Hash(seed, ii, jj, 0, 5u) * 8f) % 8) / 8.0;
                    double dot = Math.Cos(a) * (tx - di) + Math.Sin(a) * (ty - dj);
                    double fx = Fade(tx), fy = Fade(ty);
                    sum += (di == 0 ? 1 - fx : fx) * (dj == 0 ? 1 - fy : fy) * dot;
                }
                v[y * size + x] = (float)sum;
            }
            });
            return v;
        }

        private static double Fade(double t)
        {
            return t * t * t * (t * (t * 6 - 15) + 10);
        }
    }
}
