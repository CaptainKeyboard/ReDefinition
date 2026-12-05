using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Atmospheres.Sites
{
    // The cumulus sites of a weather state in a local east/north frame (P3-v4 2.4): the lattice of CumulusPopulation scaled to the body
    // (spacing on the single-cloud scale, C10), each site active when its rank is below q_Cu(Cu amount at the site centre); flat base at the
    // genus base, depth from the genus layer (the tallest site reaches its top), kappa from tau_E (P2-v4 6 I1: "in-cloud extinction per genus
    // from tau_E and the genus' depth with F1's cloud extinction rule"). No Advect() yet (P16): group and phase are fixed.
    // S0 P04c (DECISIONS D3-P04b): the record at a site centre is the record map's EXPLICIT float bilinear (SiteRecordMap.Record, the twin
    // of CloudSitesRecordBilinear), never a point lookup or the hardware filter; kappa is the record's (tau_E / depth_ref x s_v, half-rounded
    // as uploaded). The production query reads the active-site lists (SiteLists); Sample and ProjectionCovered here are the brute-force
    // scans the tests compare the lists with.
    internal sealed class CumulusField
    {
        // Advect() group id of the cumulus group G-CU (P10; constant until P16).
        internal const uint GroupCu = 1U;

        private readonly SiteRecordMap records;
        private readonly CumulusPopulation population;
        private readonly ActivationTable table;
        private readonly uint seed;
        private readonly uint phase;
        private readonly float spacingM;
        private readonly float reachM;

        internal CumulusField(SiteRecordMap records, ScaleSheet sheet, CumulusPopulation population, ActivationTable table, uint seed, uint phase = 0)
        {
            this.records = records;
            this.population = population;
            this.table = table;
            this.seed = seed;
            this.phase = phase;
            spacingM = population.SpacingM(sheet);
            reachM = population.MaxUnitSemiAxis * spacingM;
        }

        internal float SpacingM { get { return spacingM; } }

        internal uint Seed { get { return seed; } }

        internal uint Phase { get { return phase; } }

        internal SiteRecordMap Records { get { return records; } }

        internal int CellOf(float coordM)
        {
            return (int)Math.Floor(coordM / spacingM);
        }

        // The site of lattice cell (ix, iy) with its activity from the record at its centre.
        internal CumulusSite Site(int ix, int iy)
        {
            uint key = SiteHash.Cell(seed, GroupCu, phase, ix, iy);
            UnitSite u = CumulusPopulation.Head(key, ix, iy);
            SiteRecord cu;
            bool active = IsActive(u, out cu);
            return Build(key, u, cu, active);
        }

        // Activity from the head alone (centre and rank): u < q(Cu amount at the centre). The centre is (cell + jitter) x spacing in float, as
        // CloudSitesCumulusHead.
        private bool IsActive(UnitSite head, out SiteRecord cu)
        {
            cu = records.Record(head.X * spacingM, head.Y * spacingM);
            return cu.Amount > 0f && head.Rank < table.Probability(cu.Amount);
        }

        private CumulusSite Build(uint key, UnitSite u, SiteRecord cu, bool active)
        {
            population.Complete(key, ref u);
            float major, minor;
            population.UnitSemiAxes(u, out major, out minor);
            float depth = (cu.TopM - cu.BaseM) * u.Size / CumulusPopulation.SizeMax;
            return CumulusSiteKernel.Make(u.X * spacingM, u.Y * spacingM, u.Theta, major * spacingM, minor * spacingM, cu.BaseM, cu.BaseM + depth,
                cu.Kappa, u.Rank, active);
        }

        // Scan range: a site of cell i has its centre in [i, i + 1) x spacing, so cells below CellOf(c - reach) cannot reach c (exact).
        private void Range(float c, float reach, out int lo, out int hi)
        {
            lo = CellOf(c - reach);
            hi = CellOf(c + reach);
        }

        // True when (x, y) lies in the projection of an active site (the realised projected cover at full resolution; brute-force scan).
        internal bool ProjectionCovered(float x, float y)
        {
            int x0, x1, y0, y1;
            Range(x, reachM, out x0, out x1);
            Range(y, reachM, out y0, out y1);
            for (int iy = y0; iy <= y1; iy++)
            {
                for (int ix = x0; ix <= x1; ix++)
                {
                    uint key = SiteHash.Cell(seed, GroupCu, phase, ix, iy);
                    UnitSite u = CumulusPopulation.Head(key, ix, iy);
                    SiteRecord cu;
                    if (!IsActive(u, out cu))
                        continue;
                    if (CumulusSiteKernel.ProjectionContains(Build(key, u, cu, true), x, y))
                        return true;
                }
            }
            return false;
        }

        // The I2 sample of the cumulus genus at (x, y, z) for a footprint wF and a unit ray direction by the BRUTE-FORCE SCAN of every cell in
        // reach (the reference the lists are tested against; SiteLists.Sample is the query): c_vol = base step x random-overlap union of the
        // active sites' lateral footprint covers, k = the cover-weighted mean kappa of the contributing sites (order-independent), r = 0,
        // L_par = cover-weighted chord, omega0 of liquid material. contributors, when given, receives SiteLists.SiteId of every contributing
        // site.
        internal CoverageSample Sample(float x, float y, float z, float wF, float dx, float dy, float dz,
            System.Collections.Generic.List<long> contributors = null)
        {
            float pad = reachM + 0.7072f * wF;
            int x0, x1, y0, y1;
            Range(x, pad, out x0, out x1);
            Range(y, pad, out y0, out y1);
            // The base step is the genus' (one condensation level): the vertical box fraction B is common to the sites, so the union acts on
            // the lateral covers and B multiplies once: c_vol = B (1 - prod(1 - lateral_s)). Where neighbouring texels give different bases,
            // B is the largest of the contributing sites' (an approximation only across a texel edge with two bases).
            var acc = new SiteAccumulator();
            for (int iy = y0; iy <= y1; iy++)
            {
                for (int ix = x0; ix <= x1; ix++)
                {
                    // Skip before the shape is built where exact: inactive site, or the sample box wholly below the site's base.
                    uint key = SiteHash.Cell(seed, GroupCu, phase, ix, iy);
                    UnitSite u = CumulusPopulation.Head(key, ix, iy);
                    SiteRecord cu;
                    if (!IsActive(u, out cu))
                        continue;
                    float b = CumulusSiteKernel.BaseStep(z, cu.BaseM, wF);
                    if (b <= 0f)
                        continue;
                    CumulusSite s = Build(key, u, cu, true);
                    if (acc.Add(s, b, x, y, z, wF, dx, dy, dz) && contributors != null)
                        contributors.Add(SiteLists.SiteId(s.X, s.Y));
                }
            }
            return acc.Result();
        }
    }

    // The sample's accumulation over contributing sites (CloudSitesListSample's loop body): c_vol = bMax (1 - prod(1 - lat)), k = sum(b lat
    // kappa) / sum(b lat), L_par = sum(b lat chord) / sum(b lat).
    internal struct SiteAccumulator
    {
        private float clear, wSum, kSum, lSum, bMax;
        private bool started;

        // Adds a site whose base step b > 0 at z; true when it contributes (lateral cover > 0).
        internal bool Add(CumulusSite s, float b, float x, float y, float z, float wF, float dx, float dy, float dz)
        {
            if (!started)
            {
                clear = 1f;
                started = true;
            }
            float lat = CumulusSiteKernel.LateralCover(s, x, y, z, wF);
            if (lat <= 0f)
                return false;
            float c = b * lat;
            bMax = Math.Max(bMax, b);
            clear *= 1f - lat;
            wSum += c;
            kSum += c * s.Kappa;
            lSum += c * CumulusSiteKernel.Chord(s, dx, dy, dz);
            return true;
        }

        internal CoverageSample Result()
        {
            bool any = wSum > 0f;
            return new CoverageSample
            {
                CVol = any ? bMax * (1f - clear) : 0f,
                K = any ? kSum / wSum : 0f,
                R = 0f,
                LPar = any ? lSum / wSum : 0f,
                Omega0 = CloudMaterial.LiquidOmega0,
            };
        }
    }
}
