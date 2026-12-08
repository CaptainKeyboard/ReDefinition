using System;

namespace ReDefinition.Atmospheres.Sites
{
    // The realised column values a column query returns between two heights (P3-v4 2.3 / 5 I2 "Column query": c_col, m1, m2, base, top).
    // m1 and m2 are footprint means of the column optical depth and its square (the in-cloud depth is m1 / c_col).
    internal struct ColumnValues
    {
        internal float CCol;
        internal float M1;
        internal float M2;
        internal float BaseM;
        internal float TopM;
    }

    // A stratocumulus deck as a horizontally homogeneous slab [base, top] with projected cover c and in-cloud extinction kappa (constant
    // profile, own value: WP3A has no read source for the in-deck profile). The closed cell structure is P26's (P3-v4 WP5); in P03 the closed
    // deck is the slab with c = 1. Every value is a closed form; the base and top steps are box-filtered at the footprint like the cumulus
    // base (P3-v4 2.4). Float arithmetic as the HLSL twin.
    internal struct ScDeck
    {
        internal float BaseM, TopM, Cover, Kappa;

        internal ScDeck(float baseM, float topM, float cover, float kappa)
        {
            BaseM = baseM;
            TopM = topM;
            Cover = cover;
            Kappa = kappa;
        }

        internal float DepthM { get { return Math.Max(TopM - BaseM, 0f); } }

        // Vertical in-cloud optical depth.
        internal float Tau { get { return Kappa * DepthM; } }

        // Fraction of the vertical box [z - wF/2, z + wF/2] inside the slab (the box filter of base and top steps; exact also for wF > depth).
        internal float VerticalFraction(float z, float wF)
        {
            if (wF <= CumulusSiteKernel.TinyM)
                return z >= BaseM && z < TopM ? 1f : 0f;
            float lo = Math.Max(z - 0.5f * wF, BaseM), hi = Math.Min(z + 0.5f * wF, TopM);
            return hi > lo ? (hi - lo) / wF : 0f;
        }

        // Realised volume cover of a footprint sample: c x the vertical fraction.
        internal float FootprintCover(float z, float wF)
        {
            return Cover * VerticalFraction(z, wF);
        }

        // Column query between two heights (z0 < z1): the slab part inside, cover c where any part is inside.
        internal ColumnValues Column(float z0, float z1)
        {
            float lo = Math.Max(z0, BaseM), hi = Math.Min(z1, TopM);
            if (!(hi > lo) || Cover <= 0f)
                return new ColumnValues { BaseM = lo, TopM = lo };
            float tau = Kappa * (hi - lo);
            return new ColumnValues { CCol = Cover, M1 = Cover * tau, M2 = Cover * tau * tau, BaseM = lo, TopM = hi };
        }

        // Slant path from height z toward a direction with cosine-of-zenith mu (> 0, upward): realised (c, m1, m2) through the slab above z
        // (the deck's part of SunPathQuery, P3-v4 2.3; a homogeneous slab gives every path the same in-cloud depth / mu).
        internal ColumnValues SlantPathUp(float z, float mu)
        {
            ColumnValues v = Column(z, float.MaxValue);
            float m = Math.Max(mu, 1e-4f);
            v.M1 /= m;
            v.M2 /= m * m;
            return v;
        }

        // E[T] of a path with realised (c, m1, m2) from a homogeneous slab: 1 - c + c e^(-m1/c) (Prop B1).
        internal static float ExpectedTransmittance(ColumnValues v)
        {
            if (v.CCol <= 0f)
                return 1f;
            return 1f - v.CCol + v.CCol * (float)Math.Exp(-v.M1 / v.CCol);
        }

        // integral over z of FootprintCover(z, wF) x Kappa: equals Cover x Tau for every wF (the box filter keeps the column total).
        internal float ColumnTotalClosedForm()
        {
            return Cover * Tau;
        }
    }
}
