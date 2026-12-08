using System;
using ReDefinition.Atmospheres.BodyParameters;

namespace ReDefinition.Atmospheres.Sites
{
    // Counter-based hash for site properties (P3-v4 2.4: "by counter-based hash of (Seed, body, group, phase, cell)"). lowbias32 by
    // C. Wellons (public domain, "Hash function prospector", 2018): 32-bit integer operations only, identical in the HLSL twin.
    internal static class SiteHash
    {
        internal static uint Mix(uint x)
        {
            unchecked
            {
                x ^= x >> 16;
                x *= 0x7feb352dU;
                x ^= x >> 15;
                x *= 0x846ca68bU;
                x ^= x >> 16;
                return x;
            }
        }

        // The cell key: seed (holds the body), Advect() group, phase, lattice cell.
        internal static uint Cell(uint seed, uint group, uint phase, int ix, int iy)
        {
            unchecked
            {
                uint h = Mix(seed);
                h = Mix(h ^ group);
                h = Mix(h ^ phase);
                h = Mix(h ^ (uint)ix);
                h = Mix(h ^ (uint)iy);
                return h;
            }
        }

        // The k-th uniform value [0, 1) of a key (24 bits).
        internal static float Uniform(uint key, uint k)
        {
            unchecked
            {
                return (Mix(key + k * 0x9e3779b9U) >> 8) * (1f / 16777216f);
            }
        }
    }

    // A site in lattice units (spacing 1): what the hash gives for one cell, before the genus' metres and the weather state.
    internal struct UnitSite
    {
        internal float X, Y;       // centre (cell + jitter)
        internal float Size;       // size factor s (diameter and depth = typical x s)
        internal float Aspect;     // horizontal axis ratio major / minor
        internal float Theta;      // major-axis direction [rad]
        internal float Rank;       // activation rank u
    }

    // The cumulus site population (P3-v4 2.4 Sites / 2.0 Scales): a jittered lattice whose spacing follows the single-cloud scale (widthRule,
    // C10); per site a size factor, an aspect, an orientation and an activation rank by hash. Values marked (own value) are stub-level choices
    // until the generator's sourced size distribution (P3-v4 2.4 "Wood and Field 2011, exponent at source"; not read in WP3A) replaces them.
    internal sealed class CumulusPopulation
    {
        // Typical cumulus diameter, reference metres: De Vera et al. 2024 (ACP 24, 5603) cloud-fraction mode in the 400-500 m diameter bin,
        // trade cumulus over the tropical western Pacific (WP3A-SOURCES 2).
        internal const float TypicalDiameterRefM = 450f;
        // Typical cumulus depth, reference metres: the same source's mode cloud-top height 750 m minus its LCL 466 m (aspect 0.63, inside
        // its stated 0.6 +- 0.4).
        internal const float TypicalDepthRefM = 750f - 466f;
        // Size factor log-uniform in [SizeMin, SizeMax] (own value): diameter and depth scale together.
        internal const float SizeMin = 0.5f, SizeMax = 2f;
        // Horizontal aspect log-uniform in [AspectMin, AspectMax], orientation uniform (own value; no deformation axis in the stub).
        internal const float AspectMin = 0.8f, AspectMax = 1.25f;
        // Lattice spacing per typical diameter (own value): dense enough that full activation covers ~0.8 of the area, so q_Cu spans the
        // covers I1 can ask for.
        internal const float SpacingPerDiameter = 0.8f;

        internal static readonly CumulusPopulation Standard = new CumulusPopulation();

        // Diameter in lattice units of a site with size factor 1.
        internal float UnitDiameter { get { return 1f / SpacingPerDiameter; } }

        // Largest semi-axis in lattice units (size SizeMax, aspect AspectMax).
        internal float MaxUnitSemiAxis { get { return 0.5f * UnitDiameter * SizeMax * (float)Math.Sqrt(AspectMax); } }

        internal UnitSite Site(uint seed, uint group, uint phase, int ix, int iy)
        {
            uint key = SiteHash.Cell(seed, group, phase, ix, iy);
            UnitSite u = Head(key, ix, iy);
            Complete(key, ref u);
            return u;
        }

        // The part of a site that decides its activity (centre and rank), so that a scan can skip an inactive site before its shape is
        // built (exact: the shape values come from the same key either way).
        internal static UnitSite Head(uint key, int ix, int iy)
        {
            return new UnitSite
            {
                X = ix + SiteHash.Uniform(key, 0),
                Y = iy + SiteHash.Uniform(key, 1),
                Rank = SiteHash.Uniform(key, 5),
            };
        }

        // Size, aspect and orientation of a site whose Head is known.
        internal void Complete(uint key, ref UnitSite u)
        {
            float lnS0 = (float)Math.Log(SizeMin), lnS1 = (float)Math.Log(SizeMax);
            float lnA0 = (float)Math.Log(AspectMin), lnA1 = (float)Math.Log(AspectMax);
            u.Size = (float)Math.Exp(lnS0 + SiteHash.Uniform(key, 2) * (lnS1 - lnS0));
            u.Aspect = (float)Math.Exp(lnA0 + SiteHash.Uniform(key, 3) * (lnA1 - lnA0));
            u.Theta = (float)Math.PI * SiteHash.Uniform(key, 4);
        }

        // Unit-lattice semi-axes of a site (area-preserving aspect).
        internal void UnitSemiAxes(UnitSite u, out float major, out float minor)
        {
            float r = 0.5f * UnitDiameter * u.Size;
            float sa = (float)Math.Sqrt(u.Aspect);
            major = r * sa;
            minor = r / sa;
        }

        // Body metres (W-h: diameter / s_h, W-v: / s_v; depth / s_v; C10, P1-v3 2.2 through the scale sheet).
        internal float TypicalDiameterM(ScaleSheet sheet)
        {
            return (float)sheet.SingleCellWidthM(TypicalDiameterRefM);
        }

        internal float TypicalDepthM(ScaleSheet sheet)
        {
            return (float)sheet.SingleCellHeightM(TypicalDepthRefM);
        }

        internal float SpacingM(ScaleSheet sheet)
        {
            return SpacingPerDiameter * TypicalDiameterM(sheet);
        }

        // The genus layer's top above its base: the tallest site (size SizeMax).
        internal float LayerDepthRefM { get { return TypicalDepthRefM * SizeMax; } }
    }
}
