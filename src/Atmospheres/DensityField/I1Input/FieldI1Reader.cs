using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.WeatherState;

// Namespace DensityField.I1Input (not DensityField): FieldTables' key hashes the statics of every class in the field's own namespace and
// its Stub namespace; the reader's blend never enters the tables (they are calibrated in the type frame on forced covers), so it stays out
// of the key, as the vertical map does (DensityField.Terrain).
namespace ReDefinition.Atmospheres.DensityField.I1Input
{
    // ONE GENERATOR I1 KEYFRAME ON THE CPU, the fields the S0 field reads (S0-PLAN section 1 S0 scope as amended by D-P20-4: Cu and the low
    // stratiform deck (Sc + St + Ns) come from I1; P3-v4 section 5 "I1 (consumed, F2)"): per L0Cube texel the Cu amount and base, THE DECK
    // (D-P20-4): the amount of the whole low-based stratiform layer Sc + St + Ns (their shares split the same low fraction disjointly,
    // RegimeDiagnosis: ns, st and sc of fL; OverlapRule's column rule sums the same), its amount-weighted base and top (body m, the effective
    // column; Sc's where the layer is empty), the pattern velocity u_p, v_p (P2-v4 6 "used ONLY in this keyframe blend") and I1's own total
    // projected cover (the rows' reference). Decoded from the GPU record (I1Layout, 120 B stride, L0Cube index order). Ns is drawn with the
    // deck type's profile and look in S0 (its depth to NsTopE and its tau_E are not drawn); Cb is not drawn (an independent column share,
    // owned by the cell list, D-P20-3 (2)). One rule for every system kind.
    internal sealed class FieldI1Keyframe
    {
        internal double Ut { get; private set; }
        internal readonly float[] CuAmount, DeckAmount, CuBase, DeckBase, DeckTop, Up, Vp, Total;

        private FieldI1Keyframe(double ut, int n)
        {
            Ut = ut;
            CuAmount = new float[n];
            DeckAmount = new float[n];
            CuBase = new float[n];
            DeckBase = new float[n];
            DeckTop = new float[n];
            Up = new float[n];
            Vp = new float[n];
            Total = new float[n];
        }

        private static readonly int UpOffset = I1Layout.HalfScalarOffset + 2 * Array.IndexOf(I1Layout.HalfScalars, "u_p");
        private static readonly int VpOffset = I1Layout.HalfScalarOffset + 2 * Array.IndexOf(I1Layout.HalfScalars, "v_p");
        private static readonly int TotalOffset = I1Layout.ByteScalarOffset + Array.IndexOf(I1Layout.ByteScalars, "total_cover");
        // the genera of the low stratiform deck (D-P20-4)
        private static readonly int[] DeckGenera = { OverlapRule.GSc, OverlapRule.GSt, OverlapRule.GNs };

        // raw: L0Cube.Count records at I1Layout.StrideBytes (the GPU keyframe's bytes); ut: the keyframe's lattice UT; reuse: a keyframe whose
        // arrays are overwritten (no new arrays), null = new arrays.
        internal static FieldI1Keyframe FromBytes(byte[] raw, double ut, FieldI1Keyframe reuse = null)
        {
            int n = L0Cube.Count;
            if (raw == null || raw.Length < (long)n * I1Layout.StrideBytes)
                throw new ArgumentException("an I1 keyframe holds " + n + " records of " + I1Layout.StrideBytes + " bytes", "raw");
            FieldI1Keyframe k = reuse != null && reuse.CuAmount.Length == n ? reuse : new FieldI1Keyframe(ut, n);
            k.Ut = ut;
            const int cu = OverlapRule.GCu, sc = OverlapRule.GSc;
            for (int i = 0; i < n; i++)
            {
                int o = i * I1Layout.StrideBytes;
                k.CuAmount[i] = I1Layout.FromUNorm8(raw[o + I1Layout.AmountOffset + cu]);
                k.CuBase[i] = Half(raw, o + I1Layout.BaseOffset + 2 * cu);
                // THE DECK (D-P20-4): sum of the shares, amount-weighted base and top
                float amount = 0f, baseSum = 0f, topSum = 0f;
                foreach (int g in DeckGenera)
                {
                    float a = I1Layout.FromUNorm8(raw[o + I1Layout.AmountOffset + g]);
                    if (!(a > 0f)) continue;
                    amount += a;
                    baseSum += a * Half(raw, o + I1Layout.BaseOffset + 2 * g);
                    topSum += a * Half(raw, o + I1Layout.TopOffset + 2 * g);
                }
                k.DeckAmount[i] = Math.Min(1f, amount);
                k.DeckBase[i] = amount > 0f ? baseSum / amount : Half(raw, o + I1Layout.BaseOffset + 2 * sc);
                k.DeckTop[i] = amount > 0f ? topSum / amount : Half(raw, o + I1Layout.TopOffset + 2 * sc);
                k.Up[i] = Half(raw, o + UpOffset);
                k.Vp[i] = Half(raw, o + VpOffset);
                k.Total[i] = I1Layout.FromUNorm8(raw[o + TotalOffset]);
            }
            return k;
        }

        private static float Half(byte[] src, int at)
        {
            float v = HalfPrecision.FromBits((ushort)(src[at] | (src[at + 1] << 8)));
            // a NaN or infinite half never enters the field (the regime pass writes none; a stale buffer could)
            return float.IsNaN(v) || float.IsInfinity(v) ? 0f : v;
        }
    }

    // THE FIELD-SIDE I1 BLEND (S0 P20, D-P20-3 item (1); P20B-CHECK A4.5 / C5). Engine-free. Since GPF-1 the field reads the generator's
    // I1 through the GPU weather chain (Chain.FieldChainBake is its twin); the CPU map build, the coarse cube and the feed that used this
    // reader are gone. What stays is the O3 blend of a keyframe bracket at a point: the chain bake's test oracle (GpfChainTests and the
    // explore tests) and the column cover of what the field draws (BlendRows). What the field takes from I1 (D-P20-4): the Cu amount and
    // base, the DECK (Sc + St + Ns) amount and its amount-weighted base.
    // THE O3 TIME BLEND (P2-v4 6 time contract, P10-v4 O3; P3-v4 5 "keyframes, interpolated advection-aware (O3)"):
    //   Value(x, t) = (1 - a) F_k(x - u_p (t - t_k)) + a F_{k+1}(x + u_p (t_{k+1} - t)),  a = (t - t_k) / (t_{k+1} - t_k),
    //   no extrapolation beyond t_{k+1} (a clamped to [0, 1]). u_p of each term is that keyframe's own pattern velocity read at x (the plan
    //   writes u_p without a keyframe index; reading each keyframe's own is the first-order form, named in FIELD-I1-REPORT). The offsets are
    //   moved on the sphere: north / R in latitude, east / (R cos lat) in longitude. Every field the field takes (amounts and bases) is
    //   blended by the same formula.
    // GRID READS: L0CubeSampler.Bilinear at the point's latitude / longitude.
    internal static class FieldI1Reader
    {
        // The O3 blend of the read fields at (lat, lon): out[0] Cu amount, [1] deck amount (Sc + St + Ns), [2] Cu base, [3] deck base.
        internal static void Blend(FieldI1Keyframe a, FieldI1Keyframe b, double alpha, double dtA, double dtB, double latDeg, double lonDeg,
            double radiusM, float[] o)
        {
            double la, lo, lb, lob;
            // F_k at x - u_p (t - t_k): u_p of keyframe k at x
            Shift(a, latDeg, lonDeg, -dtA, radiusM, out la, out lo);
            Shift(b, latDeg, lonDeg, dtB, radiusM, out lb, out lob);
            double wa = 1.0 - alpha, wb = alpha;
            o[0] = (float)(wa * L0CubeSampler.Bilinear(a.CuAmount, la, lo) + wb * L0CubeSampler.Bilinear(b.CuAmount, lb, lob));
            o[1] = (float)(wa * L0CubeSampler.Bilinear(a.DeckAmount, la, lo) + wb * L0CubeSampler.Bilinear(b.DeckAmount, lb, lob));
            o[2] = (float)(wa * L0CubeSampler.Bilinear(a.CuBase, la, lo) + wb * L0CubeSampler.Bilinear(b.CuBase, lb, lob));
            o[3] = (float)(wa * L0CubeSampler.Bilinear(a.DeckBase, la, lo) + wb * L0CubeSampler.Bilinear(b.DeckBase, lb, lob));
        }

        // The blended I1 total cover and the S0 column cover at (lat, lon) (the rows), with the field's mapping (D-P20-4: the deck amount and
        // its weighted base / top in the deck type's slot, Sc).
        internal static void BlendRows(FieldI1Keyframe a, FieldI1Keyframe b, double alpha, double dtA, double dtB, double latDeg, double lonDeg,
            double radiusM, float lvM, float[] amount, float[] baseM, float[] topM, out double total, out double s0, out double cu, out double deck)
        {
            double la, lo, lb, lob;
            Shift(a, latDeg, lonDeg, -dtA, radiusM, out la, out lo);
            Shift(b, latDeg, lonDeg, dtB, radiusM, out lb, out lob);
            double wa = 1.0 - alpha, wb = alpha;
            total = wa * L0CubeSampler.Bilinear(a.Total, la, lo) + wb * L0CubeSampler.Bilinear(b.Total, lb, lob);
            cu = Clamp01((float)(wa * L0CubeSampler.Bilinear(a.CuAmount, la, lo) + wb * L0CubeSampler.Bilinear(b.CuAmount, lb, lob)));
            deck = Clamp01((float)(wa * L0CubeSampler.Bilinear(a.DeckAmount, la, lo) + wb * L0CubeSampler.Bilinear(b.DeckAmount, lb, lob)));
            double deckBase = wa * L0CubeSampler.Bilinear(a.DeckBase, la, lo) + wb * L0CubeSampler.Bilinear(b.DeckBase, lb, lob);
            double deckTop = wa * L0CubeSampler.Bilinear(a.DeckTop, la, lo) + wb * L0CubeSampler.Bilinear(b.DeckTop, lb, lob);
            Array.Clear(amount, 0, amount.Length);
            amount[OverlapRule.GCu] = (float)cu;
            amount[OverlapRule.GSc] = (float)deck;
            baseM[OverlapRule.GSc] = (float)deckBase;
            topM[OverlapRule.GSc] = (float)deckTop;
            // THE SHARED COLUMN RULE (D-P20-2 (2), OverlapRule.ColumnCover = HLSL I1ColumnCover) on what the field draws
            s0 = OverlapRule.ColumnCover(amount, baseM, topM, lvM);
        }

        private static void Shift(FieldI1Keyframe k, double latDeg, double lonDeg, double dt, double radiusM, out double lat, out double lon)
        {
            double up = L0CubeSampler.Bilinear(k.Up, latDeg, lonDeg), vp = L0CubeSampler.Bilinear(k.Vp, latDeg, lonDeg);
            double cos = Math.Max(1e-6, Math.Cos(latDeg * Math.PI / 180.0));
            lat = Math.Max(-90.0, Math.Min(90.0, latDeg + vp * dt / radiusM * 180.0 / Math.PI));
            lon = Wrap(lonDeg + up * dt / (radiusM * cos) * 180.0 / Math.PI);
        }

        private static double Wrap(double lonDeg)
        {
            return (lonDeg + 540.0) % 360.0 - 180.0;
        }

        private static float Clamp01(float v)
        {
            return v < 0f ? 0f : (v > 1f ? 1f : v);
        }
    }
}
