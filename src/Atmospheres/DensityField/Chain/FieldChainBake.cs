using System;
using ReDefinition.Atmospheres.BodyParameters;

namespace ReDefinition.Atmospheres.DensityField.Chain
{
    // GPF-1 item 2 THE CHAIN'S LAYOUT AND ITS BAKE TWIN (engine-free; the CPU oracle of ReDefinitionAtmospheresFieldChain.compute ChainBake,
    // DESIGN-GPU-FIELD rev 2 3.1 / 7.2; D-GF-17: the L0Cube frame). The chain's levels l >= 0 are one Texture2DArray pair of 6 slices:
    //   Cover  RGBAHalf: Cu amount, deck amount (Sc + St + Ns), total cover, precip rate
    //   Height RGBAHalf: Cu amount x Cu base, deck amount x deck base, deck amount x deck top (body m), 0 (premultiplied: the box means of the
    //          mip chain then give the amount-weighted heights, D17)
    // Level 0: N interior texels per face (the packed state's face size) and a gutter of Gutter texels a side, evaluated at its own
    // directions on the face's plane continued past the edges; the gutter is a power of two, so it halves with every level and one texture
    // coordinate holds for every level (Uv).
    // The bake twin is FieldI1Reader's O3 blend (Blend / Shift: each keyframe moved by its own pattern velocity read at the texel, the
    // offsets on the sphere) on the packed fields, every read L0CubeSampler's bilinear with ghost reads, in double.
    internal static class FieldChainBake
    {
        // [CLAUDE] levels l 0 .. Levels - 1 with a gutter of at least one texel (the design reads l <= 4-5: map view, 5 000 km)
        internal const int Levels = 6;
        internal const int Gutter = 1 << (Levels - 1);

        internal static int Size(int n) { return n + 2 * Gutter; }

        // the equal-angle coordinate of output texel k (0 .. Size - 1) at level 0 (beyond +-1 in the gutter)
        internal static double Coordinate(int n, int k) { return (k - Gutter + 0.5) / n * 2.0 - 1.0; }

        // the unit L0-frame direction of output texel (face, column i, row j) at level 0
        internal static void Direction(int n, int face, int i, int j, out double x, out double y, out double z)
        {
            double a = Math.Tan(Math.PI / 4.0 * Coordinate(n, i)), b = Math.Tan(Math.PI / 4.0 * Coordinate(n, j));
            L0CubeSampler.FaceDir(face, a, b, out x, out y, out z);
            double l = Math.Sqrt(x * x + y * y + z * z);
            x /= l;
            y /= l;
            z /= l;
        }

        // the texture coordinate (0 .. 1 over the whole level, gutter included) of an equal-angle face coordinate u in [-1, 1]: the same at
        // every level (FieldChainRead's twin)
        internal static double Uv(int n, double u) { return (Gutter + (u + 1.0) * 0.5 * n) / Size(n); }

        // the packed keyframe's fields as float arrays (the bake's reads)
        internal sealed class Fields
        {
            internal readonly int N;
            internal readonly float[] Cu, Deck, Total, CuBase, DeckBase, DeckTop, Precip, Up, Vp;

            internal Fields(uint[] packed, int n)
            {
                if (packed == null || packed.Length < 4 * 6 * n * n) throw new ArgumentException("a packed keyframe of 6 n^2 texels", "packed");
                N = n;
                int c = 6 * n * n;
                Cu = new float[c];
                Deck = new float[c];
                Total = new float[c];
                CuBase = new float[c];
                DeckBase = new float[c];
                DeckTop = new float[c];
                Precip = new float[c];
                Up = new float[c];
                Vp = new float[c];
                for (int t = 0; t < c; t++)
                {
                    Cu[t] = FieldChainState.CuAmount(packed, t);
                    Deck[t] = FieldChainState.DeckAmount(packed, t);
                    Total[t] = FieldChainState.Total(packed, t);
                    CuBase[t] = FieldChainState.CuBase(packed, t);
                    DeckBase[t] = FieldChainState.DeckBase(packed, t);
                    DeckTop[t] = FieldChainState.DeckTop(packed, t);
                    Precip[t] = FieldChainState.Precip(packed, t);
                    Up[t] = FieldChainState.Up(packed, t);
                    Vp[t] = FieldChainState.Vp(packed, t);
                }
            }
        }

        // The baked level-0 texel (face, i, j): cover[4] (Cu, deck, total, precip) and height[4] (premultiplied, as the kernel writes).
        internal static void Texel(Fields a, Fields b, double alpha, double dtA, double dtB, double radiusM, int nOut, int face, int i, int j,
            double[] cover, double[] height)
        {
            double x, y, z;
            Direction(nOut, face, i, j, out x, out y, out z);
            double lat = Math.Atan2(y, Math.Sqrt(x * x + z * z)), lon = Math.Atan2(z, x);
            var va = new double[7];
            var vb = new double[7];
            Shifted(a, lat, lon, -dtA, radiusM, va);
            Shifted(b, lat, lon, dtB, radiusM, vb);
            double wa = 1.0 - alpha, wb = alpha;
            double cu = Clamp01(wa * va[0] + wb * vb[0]), deck = Clamp01(wa * va[1] + wb * vb[1]);
            cover[0] = cu;
            cover[1] = deck;
            cover[2] = Clamp01(wa * va[2] + wb * vb[2]);
            cover[3] = Math.Max(0.0, wa * va[6] + wb * vb[6]);
            height[0] = cu * (wa * va[3] + wb * vb[3]);
            height[1] = deck * (wa * va[4] + wb * vb[4]);
            height[2] = deck * (wa * va[5] + wb * vb[5]);
            height[3] = 0.0;
        }

        // keyframe k at (lat, lon) rad moved by its own pattern velocity over dt (s); o: Cu, deck, total, Cu base, deck base, deck top, precip
        private static void Shifted(Fields k, double lat, double lon, double dt, double radiusM, double[] o)
        {
            double up = Read(k.Up, k.N, lat, lon), vp = Read(k.Vp, k.N, lat, lon);
            double c = Math.Max(1e-6, Math.Cos(lat));
            double lat2 = Math.Max(-0.5 * Math.PI, Math.Min(0.5 * Math.PI, lat + vp * dt / radiusM));
            double lon2 = lon + up * dt / (radiusM * c);
            o[0] = Read(k.Cu, k.N, lat2, lon2);
            o[1] = Read(k.Deck, k.N, lat2, lon2);
            o[2] = Read(k.Total, k.N, lat2, lon2);
            o[3] = Read(k.CuBase, k.N, lat2, lon2);
            o[4] = Read(k.DeckBase, k.N, lat2, lon2);
            o[5] = Read(k.DeckTop, k.N, lat2, lon2);
            o[6] = Read(k.Precip, k.N, lat2, lon2);
        }

        private static double Read(float[] v, int n, double lat, double lon)
        {
            return L0CubeSampler.BilinearDir(v, n, Math.Cos(lat) * Math.Cos(lon), Math.Sin(lat), Math.Cos(lat) * Math.Sin(lon));
        }

        private static double Clamp01(double v) { return v < 0.0 ? 0.0 : (v > 1.0 ? 1.0 : v); }
    }
}
