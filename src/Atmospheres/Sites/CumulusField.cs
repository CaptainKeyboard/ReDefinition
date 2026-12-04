using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Atmospheres.Sites
{
    // The cumulus sites of a weather state in a local east/north frame (P3-v4 2.4): the lattice of CumulusPopulation scaled to the body
    // (spacing on the single-cloud scale, C10), each site active when its rank is below q_Cu(Cu amount at the site centre); flat base at the
    // genus base, depth from the genus layer (the tallest site reaches its top), kappa from tau_E (P2-v4 6 I1: "in-cloud extinction per genus
    // from tau_E and the genus' depth with F1's cloud extinction rule"). No Advect() yet (P16): group and phase are fixed.
    internal sealed class CumulusField
    {
        // Advect() group id of the cumulus group G-CU (P10; constant until P16).
        internal const uint GroupCu = 1U;

        private readonly IWeatherStateView weather;
        private readonly ScaleSheet sheet;
        private readonly CumulusPopulation population;
        private readonly ActivationTable table;
        private readonly uint seed;
        private readonly float spacingM;
        private readonly float reachM;

        internal CumulusField(IWeatherStateView weather, ScaleSheet sheet, CumulusPopulation population, ActivationTable table, uint seed)
        {
            this.weather = weather;
            this.sheet = sheet;
            this.population = population;
            this.table = table;
            this.seed = seed;
            spacingM = population.SpacingM(sheet);
            reachM = population.MaxUnitSemiAxis * spacingM;
        }

        internal float SpacingM { get { return spacingM; } }

        internal int CellOf(float coordM)
        {
            return (int)Math.Floor(coordM / spacingM);
        }

        // The site of lattice cell (ix, iy) with its activity from the weather state at its centre.
        internal CumulusSite Site(int ix, int iy)
        {
            uint key = SiteHash.Cell(seed, GroupCu, 0, ix, iy);
            UnitSite u = CumulusPopulation.Head(key, ix, iy);
            GenusRecord cu;
            bool active = IsActive(u, out cu);
            return Build(key, u, cu, active);
        }

        // Activity from the head alone (centre and rank): u < q(Cu amount at the centre).
        private bool IsActive(UnitSite head, out GenusRecord cu)
        {
            cu = weather.At(head.X * spacingM, head.Y * spacingM)[Genus.Cu];
            return cu.Amount > 0f && head.Rank < table.Probability(cu.Amount);
        }

        private CumulusSite Build(uint key, UnitSite u, GenusRecord cu, bool active)
        {
            population.Complete(key, ref u);
            float major, minor;
            population.UnitSemiAxes(u, out major, out minor);
            float depth = cu.DepthM * u.Size / CumulusPopulation.SizeMax;
            float kappa = cu.DepthM > 0f ? (float)sheet.ExtinctionPerM(cu.TauE / sheet.ReferenceHeightM(cu.DepthM), ExtinctionMedium.CloudMaterial) : 0f;
            return CumulusSiteKernel.Make(u.X * spacingM, u.Y * spacingM, u.Theta, major * spacingM, minor * spacingM, cu.BaseM, cu.BaseM + depth,
                kappa, u.Rank, active);
        }

        // Scan range: a site of cell i has its centre in [i, i + 1) x spacing, so cells below CellOf(c - reach) cannot reach c (exact).
        private void Range(float c, float reach, out int lo, out int hi)
        {
            lo = CellOf(c - reach);
            hi = CellOf(c + reach);
        }

        // True when (x, y) lies in the projection of an active site (the realised projected cover at full resolution).
        internal bool ProjectionCovered(float x, float y)
        {
            int x0, x1, y0, y1;
            Range(x, reachM, out x0, out x1);
            Range(y, reachM, out y0, out y1);
            for (int iy = y0; iy <= y1; iy++)
            {
                for (int ix = x0; ix <= x1; ix++)
                {
                    uint key = SiteHash.Cell(seed, GroupCu, 0, ix, iy);
                    UnitSite u = CumulusPopulation.Head(key, ix, iy);
                    GenusRecord cu;
                    if (!IsActive(u, out cu))
                        continue;
                    if (CumulusSiteKernel.ProjectionContains(Build(key, u, cu, true), x, y))
                        return true;
                }
            }
            return false;
        }

        // The I2 sample of the cumulus genus at (x, y, z) for a footprint wF and a unit ray direction (P3-v4 5 I2 subset Step() reads):
        // c_vol = base step x random-overlap union of the active sites' lateral footprint covers, k = the genus' kappa, r = 0 (no sub-footprint texture before
        // P04), L_par = cover-weighted chord of the contributing sites along the ray, omega0 of liquid material.
        internal CoverageSample Sample(float x, float y, float z, float wF, float dx, float dy, float dz)
        {
            float pad = reachM + 0.7072f * wF;
            int x0, x1, y0, y1;
            Range(x, pad, out x0, out x1);
            Range(y, pad, out y0, out y1);
            // The base step is the genus' (one condensation level): the vertical box fraction B is common to the sites, so the union acts on
            // the lateral covers and B multiplies once: c_vol = B (1 - prod(1 - lateral_s)). Where neighbouring texels give different bases,
            // B is the largest of the contributing sites' (an approximation only across a texel edge with two bases).
            float clear = 1f, wSum = 0f, lSum = 0f, kappa = 0f, bMax = 0f;
            for (int iy = y0; iy <= y1; iy++)
            {
                for (int ix = x0; ix <= x1; ix++)
                {
                    // Skip before the shape is built where exact: inactive site, or the sample box wholly below the site's base.
                    uint key = SiteHash.Cell(seed, GroupCu, 0, ix, iy);
                    UnitSite u = CumulusPopulation.Head(key, ix, iy);
                    GenusRecord cu;
                    if (!IsActive(u, out cu))
                        continue;
                    float b = CumulusSiteKernel.BaseStep(z, cu.BaseM, wF);
                    if (b <= 0f)
                        continue;
                    CumulusSite s = Build(key, u, cu, true);
                    float lat = CumulusSiteKernel.LateralCover(s, x, y, z, wF);
                    if (lat <= 0f)
                        continue;
                    float c = b * lat;
                    bMax = Math.Max(bMax, b);
                    clear *= 1f - lat;
                    wSum += c;
                    lSum += c * CumulusSiteKernel.Chord(s, dx, dy, dz);
                    kappa = s.Kappa;
                }
            }
            return new CoverageSample
            {
                CVol = bMax * (1f - clear),
                K = kappa,
                R = 0f,
                LPar = wSum > 0f ? lSum / wSum : 0f,
                Omega0 = CloudMaterial.LiquidOmega0,
            };
        }
    }
}
