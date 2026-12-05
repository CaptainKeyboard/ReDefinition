using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Atmospheres.Sites
{
    // One list entry, 48 bytes, the layout of CloudSiteEntry in CloudSites.cginc (the GPU buffer's stride).
    [StructLayout(LayoutKind.Sequential)]
    internal struct CloudSiteEntry
    {
        internal const int Stride = 48;

        public float X, Y, Cos, Sin;
        public float Major, Minor, Base, Top;
        public float Kappa;
        public int Sx0, Sy0;
        public float Pad;
    }

    // The host contract of the active-site list build (S0 P04c; ReDefinitionAtmospheresSiteLists.compute): the list region in lattice cells,
    // the candidate region (grown by ReachCells), and the parameter words the build reads from a uint buffer. Every integer and the seed
    // reach the GPU as their 32 bits (uint buffer), never through a float (D3-P04b SEED: 0x50335354 through a float arrives +44).
    internal sealed class SiteListLayout
    {
        // Cells a site's bounding box reaches beyond its own cell on each side (CLOUD_SITES_REACH_CELLS): the largest semi-axis is
        // CumulusPopulation.MaxUnitSemiAxis = 1.398 spacings, x 1.0001 + 1 mm, below 2 (checked in the constructor).
        internal const int ReachCells = 2;
        // Threads per group of the per-cell kernels and values per scan block (SITE_LISTS_GROUP, SITE_LISTS_SCAN).
        internal const int GroupSize = 256;
        internal const int ScanBlock = 1024;
        // Dispatch limit per dimension (D3D11).
        internal const int MaxGroups = 65535;

        // Parameter words (P_* in the compute shader).
        internal const int ParamSeed = 0, ParamPhase = 1, ParamCandX0 = 2, ParamCandY0 = 3, ParamCandNx = 4, ParamCandNy = 5, ParamListX0 = 6,
            ParamListY0 = 7, ParamListNx = 8, ParamListNy = 9, ParamCapacity = 10, ParamBlocks = 11, ParamCount = 16;

        internal readonly int ListX0, ListY0, ListNx, ListNy;
        internal readonly float SpacingM;

        internal SiteListLayout(int listX0, int listY0, int listNx, int listNy, float spacingM)
        {
            if (listNx <= 0 || listNy <= 0)
                throw new ArgumentException("empty list region");
            if (CumulusPopulation.Standard.MaxUnitSemiAxis * 1.0001f + 1e-3f / spacingM >= ReachCells)
                throw new InvalidOperationException("a site's bounding box can reach beyond ReachCells");
            ListX0 = listX0;
            ListY0 = listY0;
            ListNx = listNx;
            ListNy = listNy;
            SpacingM = spacingM;
            // The query receives the list grid as a float4 (exact below 2^24); the kernels index cells with one dispatch dimension.
            const int exact = 1 << 24;
            if (Math.Abs((long)listX0) + listNx >= exact || Math.Abs((long)listY0) + listNy >= exact)
                throw new ArgumentException("list grid beyond 2^24 cells");
            if (Groups(CandidateCells, GroupSize) > MaxGroups || Groups(ListCells + 1, ScanBlock) > MaxGroups)
                throw new ArgumentException("list region too large for one dispatch dimension");
        }

        // The list region holding every lattice cell of the rectangle [x0, x1] x [y0, y1] (metres).
        internal static SiteListLayout Covering(float x0, float y0, float x1, float y1, float spacingM)
        {
            int cx0 = (int)Math.Floor(x0 / spacingM), cy0 = (int)Math.Floor(y0 / spacingM);
            int cx1 = (int)Math.Floor(x1 / spacingM), cy1 = (int)Math.Floor(y1 / spacingM);
            return new SiteListLayout(cx0, cy0, cx1 - cx0 + 1, cy1 - cy0 + 1, spacingM);
        }

        internal int CandX0 { get { return ListX0 - ReachCells; } }
        internal int CandY0 { get { return ListY0 - ReachCells; } }
        internal int CandNx { get { return ListNx + 2 * ReachCells; } }
        internal int CandNy { get { return ListNy + 2 * ReachCells; } }
        internal int CandidateCells { get { return CandNx * CandNy; } }
        internal int ListCells { get { return ListNx * ListNy; } }

        // Scan blocks over the n + 1 head words.
        internal int ScanBlocks { get { return Groups(ListCells + 1, ScanBlock); } }

        internal static int Groups(int items, int perGroup)
        {
            return (items + perGroup - 1) / perGroup;
        }

        // The parameter words for one build (seed and integers as bits).
        internal uint[] Params(uint seed, uint phase, uint capacity)
        {
            var p = new uint[ParamCount];
            p[ParamSeed] = seed;
            p[ParamPhase] = phase;
            p[ParamCandX0] = unchecked((uint)CandX0);
            p[ParamCandY0] = unchecked((uint)CandY0);
            p[ParamCandNx] = (uint)CandNx;
            p[ParamCandNy] = (uint)CandNy;
            p[ParamListX0] = unchecked((uint)ListX0);
            p[ParamListY0] = unchecked((uint)ListY0);
            p[ParamListNx] = (uint)ListNx;
            p[ParamListNy] = (uint)ListNy;
            p[ParamCapacity] = capacity;
            p[ParamBlocks] = (uint)ScanBlocks;
            return p;
        }

        // The query's grid constant (_SiteListGrid).
        internal void Grid(out float x0, out float y0, out float nx, out float ny)
        {
            x0 = ListX0;
            y0 = ListY0;
            nx = ListNx;
            ny = ListNy;
        }
    }

    // The per-lattice-cell lists of the ACTIVE cumulus sites (S0 P04c, DECISIONS D3-P04b (b)): the CPU twin of the GPU build
    // (ReDefinitionAtmospheresSiteLists.compute) and of the query (CloudSitesListSample). Same candidate set, same order (candidates of a
    // list cell: dy outer, dx inner, ascending, over the (2 ReachCells + 1)^2 neighbourhood), same entries; heads are n + 1 exclusive offsets.
    internal sealed class SiteLists
    {
        internal readonly SiteListLayout Layout;
        // Per candidate cell: active, its entry and its bounding cells (sx1 < sx0 when inactive).
        internal readonly bool[] Active;
        internal readonly CloudSiteEntry[] Candidates;
        internal readonly int[] Boxes;
        internal readonly uint[] Heads;
        internal readonly CloudSiteEntry[] Entries;
        internal readonly int ActiveSites;
        internal readonly int MaxPerCell;

        private SiteLists(SiteListLayout layout, bool[] active, CloudSiteEntry[] candidates, int[] boxes, uint[] heads, CloudSiteEntry[] entries,
            int activeSites, int maxPerCell)
        {
            Layout = layout;
            Active = active;
            Candidates = candidates;
            Boxes = boxes;
            Heads = heads;
            Entries = entries;
            ActiveSites = activeSites;
            MaxPerCell = maxPerCell;
        }

        // A key of a site for set comparisons: the bits of its centre (x, y).
        internal static long SiteId(float x, float y)
        {
            return ((long)BitConverter.ToInt32(BitConverter.GetBytes(x), 0) << 32) | (uint)BitConverter.ToInt32(BitConverter.GetBytes(y), 0);
        }

        // The bounding cells of a site's widest cross-section, x 1.0001 + 1 mm (CloudSitesBoundingCells).
        internal static void BoundingCells(CumulusSite s, float spacingM, out int sx0, out int sy0, out int sx1, out int sy1)
        {
            float a = s.SemiMajorM, b = s.SemiMinorM, c = s.CosTheta, sn = s.SinTheta;
            float ex = (float)Math.Sqrt(a * c * (a * c) + b * sn * (b * sn)) * 1.0001f + 1e-3f;
            float ey = (float)Math.Sqrt(a * sn * (a * sn) + b * c * (b * c)) * 1.0001f + 1e-3f;
            sx0 = (int)Math.Floor((s.X - ex) / spacingM);
            sy0 = (int)Math.Floor((s.Y - ey) / spacingM);
            sx1 = (int)Math.Floor((s.X + ex) / spacingM);
            sy1 = (int)Math.Floor((s.Y + ey) / spacingM);
        }

        internal static CumulusSite SiteOf(CloudSiteEntry e)
        {
            return CumulusSiteKernel.MakeAxis(e.X, e.Y, e.Cos, e.Sin, e.Major, e.Minor, e.Base, e.Top, e.Kappa, 0f, true);
        }

        internal static SiteLists Build(CumulusField field, SiteListLayout layout)
        {
            int cn = layout.CandidateCells;
            var active = new bool[cn];
            var cand = new CloudSiteEntry[cn];
            var boxes = new int[cn * 4];
            int activeSites = 0;
            for (int i = 0; i < cn; i++)
            {
                int ix = layout.CandX0 + i % layout.CandNx, iy = layout.CandY0 + i / layout.CandNx;
                CumulusSite s = field.Site(ix, iy);
                boxes[i * 4] = 1;
                boxes[i * 4 + 1] = 1;
                if (!s.Active)
                    continue;
                active[i] = true;
                activeSites++;
                int sx0, sy0, sx1, sy1;
                BoundingCells(s, field.SpacingM, out sx0, out sy0, out sx1, out sy1);
                boxes[i * 4] = sx0;
                boxes[i * 4 + 1] = sy0;
                boxes[i * 4 + 2] = sx1;
                boxes[i * 4 + 3] = sy1;
                cand[i] = new CloudSiteEntry
                {
                    X = s.X, Y = s.Y, Cos = s.CosTheta, Sin = s.SinTheta, Major = s.SemiMajorM, Minor = s.SemiMinorM, Base = s.BaseM, Top = s.TopM,
                    Kappa = s.Kappa, Sx0 = sx0, Sy0 = sy0,
                };
            }

            int n = layout.ListCells;
            var heads = new uint[n + 1];
            var entries = new List<CloudSiteEntry>();
            int maxPerCell = 0;
            for (int t = 0; t < n; t++)
            {
                heads[t] = (uint)entries.Count;
                int cx = layout.ListX0 + t % layout.ListNx, cy = layout.ListY0 + t / layout.ListNx;
                int count = 0;
                for (int dy = -SiteListLayout.ReachCells; dy <= SiteListLayout.ReachCells; dy++)
                {
                    for (int dx = -SiteListLayout.ReachCells; dx <= SiteListLayout.ReachCells; dx++)
                    {
                        int c = (cy + dy - layout.CandY0) * layout.CandNx + (cx + dx - layout.CandX0);
                        if (cx >= boxes[c * 4] && cx <= boxes[c * 4 + 2] && cy >= boxes[c * 4 + 1] && cy <= boxes[c * 4 + 3])
                        {
                            entries.Add(cand[c]);
                            count++;
                        }
                    }
                }
                maxPerCell = Math.Max(maxPerCell, count);
            }
            heads[n] = (uint)entries.Count;
            return new SiteLists(layout, active, cand, boxes, heads, entries.ToArray(), activeSites, maxPerCell);
        }

        // The query (CloudSitesListSample): the cells the w_f box touches inside the grid, each site once (at the first cell of its range x
        // the box's range inside the grid). contributors, when given, receives SiteId of every contributing site.
        internal CoverageSample Sample(float x, float y, float z, float wF, float dx, float dy, float dz, List<long> contributors = null)
        {
            return Sample(Entries, x, y, z, wF, dx, dy, dz, contributors);
        }

        // The same over another entry array of the same heads (the order-independence test permutes entries within a cell).
        internal CoverageSample Sample(CloudSiteEntry[] entries, float x, float y, float z, float wF, float dx, float dy, float dz,
            List<long> contributors = null)
        {
            SiteListLayout l = Layout;
            float a = l.SpacingM, hw = 0.5f * wF;
            int lx0 = Math.Max((int)Math.Floor((x - hw) / a), l.ListX0), lx1 = Math.Min((int)Math.Floor((x + hw) / a), l.ListX0 + l.ListNx - 1);
            int ly0 = Math.Max((int)Math.Floor((y - hw) / a), l.ListY0), ly1 = Math.Min((int)Math.Floor((y + hw) / a), l.ListY0 + l.ListNy - 1);
            var acc = new SiteAccumulator();
            for (int iy = ly0; iy <= ly1; iy++)
            {
                for (int ix = lx0; ix <= lx1; ix++)
                {
                    int t = (iy - l.ListY0) * l.ListNx + (ix - l.ListX0);
                    for (uint k = Heads[t]; k < Heads[t + 1]; k++)
                    {
                        CloudSiteEntry e = entries[k];
                        if (Math.Max(lx0, e.Sx0) != ix || Math.Max(ly0, e.Sy0) != iy)
                            continue;
                        float b = CumulusSiteKernel.BaseStep(z, e.Base, wF);
                        if (b <= 0f)
                            continue;
                        if (acc.Add(SiteOf(e), b, x, y, z, wF, dx, dy, dz) && contributors != null)
                            contributors.Add(SiteId(e.X, e.Y));
                    }
                }
            }
            return acc.Result();
        }

        // Bytes of the persistent lists (heads + entries) and of the build's transient candidate buffers (entry + int4 box per candidate).
        internal long ListBytes { get { return Heads.Length * 4L + Entries.Length * (long)CloudSiteEntry.Stride; } }
        internal long CandidateBytes { get { return Layout.CandidateCells * (long)(CloudSiteEntry.Stride + 16); } }
    }
}
