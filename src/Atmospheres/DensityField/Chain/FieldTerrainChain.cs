using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.WeatherState;
using VerticalMap = ReDefinition.Atmospheres.DensityField.Terrain.FieldVerticalMap;

namespace ReDefinition.Atmospheres.DensityField.Chain
{
    // GPF-1 item 4 THE TERRAIN CHAIN AND THE LIFT MAX CHAIN (DESIGN-GPU-FIELD rev 3 3.1 "Terrain chain h_eff / Delta ... box mips" and "Lift:
    // MAX mip chain (R16F)"; D-GF-20 (2); D1 B). CPU twin (engine-free) of the GPU's _FsChainTerrain / _FsChainLift and of the lift pass
    // (ReDefinitionAtmospheresFieldChain.compute ChainLift).
    //   TERRAIN: per texel of the weather chain's layout (FieldChainBake: N interior + Gutter a side, the same uv at every level) h_eff and
    //   Delta = h_real - h_eff (halves, RGHalf), level 0 at the texel's direction from P11's rasters (L0CubeSampler, bilinear; h_real = max(h, 0)
    //   on an ocean body), every further level the box mean of the one below (rounded to half). Static per body: built once at bind and
    //   uploaded bit for bit, so GPU == CPU by construction. The field reads it as the weather (trilinear at the sample's lambda) and its
    //   ranges as the chain's bound (four texels per level, the brilinear read's levels floor(ReadLevel(lambda(wF))) ..
    //   ceil(ReadLevel(lambda(wFar))), FieldChainRead.Bound).
    //   LIFT: per texel of every level the largest lift of a type's cloud MATERIAL above its flat slab top hi_t = TopM + BandM / 2 that a read
    //   at that level can give inside the texel's area (the bilinear cells that touch it: its 3 x 3 neighbours), the P17 material bound
    //   (the formula of P17's lift tiles, which GPF-1 retired) on the chain's own per-texel values: shift = dMax + max(0, Delta max) bTop, bTop = max(0, 1 -
    //   (hi + dMin - h_eff max) / H_b), the deltas over the neighbours with amount > 0 only (the read's delta is their convex combination), H_b
    //   the end of [HbLo, HbHi] that maximises bTop (the field's H_b follows the camera; the chain must not). Then the MAX of the level below's
    //   four children (a level-L texel bounds every read at levels <= L in its area). Padded up (x LiftPad + LiftPadM) before the half
    //   rounding. The game computes it on the GPU after every bake (FieldChainGpu); BakeLift is the twin.
    internal sealed class FieldTerrainChain
    {
        // [CLAUDE] the shortest level-0 texel side in metres at R relative to R (pi / 2) / N over the face AND its gutter (equal-angle
        // coordinate up to 1 + 2 Gutter / N = 1.25: cos(5 pi / 16) = 0.5556); the lift walk's stretch bound (twin FS_LIFT_METRIC)
        internal const float MetricLow = 0.5555f;
        // [CLAUDE] the lift's padding before the half rounding (rounding to nearest may lose up to 1/2048 relative)
        internal const float LiftPad = 1.001f, LiftPadM = 1f;

        internal readonly int N, Levels;
        // per level: 6 slices of Side(l)^2 texels; Terrain 2 halves (h_eff, Delta), Lift 1 half, Spread 1 half (D-GF-28: the GPU's lift
        // chain is RG, lift and spread)
        internal readonly ushort[][] Terrain, Lift, Spread;
        // the largest lift of the top level (m): the walk's extended sphere (_FsTerrainInfo.w); the largest types' offset spread S (m)
        internal float LiftMaxM, SpreadMaxM;
        internal string Note = "";

        private FieldTerrainChain(int n)
        {
            N = n;
            Levels = FieldChainBake.Levels;
            Terrain = new ushort[Levels][];
            Lift = new ushort[Levels][];
            Spread = new ushort[Levels][];
            for (int l = 0; l < Levels; l++)
            {
                int s = Side(l);
                Terrain[l] = new ushort[6 * s * s * 2];
                Lift[l] = new ushort[6 * s * s];
                Spread[l] = new ushort[6 * s * s];
            }
        }

        internal int Side(int l) { return FieldChainBake.Size(N) >> l; }

        // ---------------------------------------------------------------- fills

        // fill(x, y, z) at the unit L0-frame direction of every level-0 texel (gutter included): (h_eff, Delta)
        internal static FieldTerrainChain FromFunction(int n, Func<double, double, double, float[], bool> fill, string note)
        {
            var r = new FieldTerrainChain(n);
            int s = r.Side(0);
            FieldParallel.For(0, 6 * s, row =>
            {
                int f = row / s, j = row % s;
                var o = new float[2];
                for (int i = 0; i < s; i++)
                {
                    double x, y, z;
                    FieldChainBake.Direction(n, f, i, j, out x, out y, out z);
                    o[0] = 0f;
                    o[1] = 0f;
                    fill(x, y, z, o);
                    int k = ((f * s + j) * s + i) * 2;
                    r.Terrain[0][k] = HalfPrecision.ToBits(o[0]);
                    r.Terrain[0][k + 1] = HalfPrecision.ToBits(o[1]);
                }
            });
            r.BuildMips();
            r.Note = note ?? "";
            return r;
        }

        // P11's rasters on the L0 cube (TerrainRaster.Heights / HEff, L0Cube.N a face side): the game's terrain chain
        internal static FieldTerrainChain FromRasters(int n, float[] heights, float[] hEff, bool ocean)
        {
            if (heights == null || hEff == null) throw new ArgumentNullException(heights == null ? "heights" : "hEff");
            int rn = (int)Math.Round(Math.Sqrt(heights.Length / 6.0));
            return FromFunction(n, (x, y, z, o) =>
            {
                double hr = L0CubeSampler.BilinearDir(heights, rn, x, y, z), he = L0CubeSampler.BilinearDir(hEff, rn, x, y, z);
                if (ocean) hr = Math.Max(hr, 0.0);
                o[0] = (float)he;
                o[1] = (float)(hr - he);
                return true;
            }, "terrain chain from P11's rasters (N " + n + ")");
        }

        // A chart's vertical map on the chain (the player's scenes, synthetic tests): every texel's direction into the place's chart, the
        // map's h_eff and Delta there (its bilinear read, clamped at its edge); null: flat ground at groundM
        internal static FieldTerrainChain FromChart(VerticalMap vm, PlaceFrame place, int n, float groundM)
        {
            return FromFunction(n, (x, y, z, o) =>
            {
                if (vm == null)
                {
                    o[0] = groundM;
                    return true;
                }
                double cx, cy, cz;
                place.Chart(new Double3(x, z, y) * place.RadiusM, out cx, out cy, out cz);
                var v4 = new float[4];
                vm.Sample((float)cx, (float)cy, v4);
                o[0] = v4[VerticalMap.ChH];
                o[1] = v4[VerticalMap.ChD];
                return true;
            }, vm == null ? "flat terrain chain" : "terrain chain from " + vm.Note);
        }

        private void BuildMips()
        {
            for (int l = 1; l < Levels; l++)
            {
                int s = Side(l - 1), d = s / 2;
                ushort[] src = Terrain[l - 1], dst = Terrain[l];
                for (int f = 0; f < 6; f++)
                for (int j = 0; j < d; j++)
                for (int i = 0; i < d; i++)
                for (int q = 0; q < 2; q++)
                {
                    float sum = 0f;
                    for (int dj = 0; dj < 2; dj++)
                    for (int di = 0; di < 2; di++)
                        sum += HalfPrecision.FromBits(src[((f * s + 2 * j + dj) * s + 2 * i + di) * 2 + q]);
                    dst[((f * d + j) * d + i) * 2 + q] = HalfPrecision.ToBits(0.25f * sum);
                }
            }
        }

        // ---------------------------------------------------------------- the lift max chain (twin of the kernel ChainLift)

        // the lift pass's numbers: per type the flat top TopM and the slab top hi = TopM + BandM / 2, the types' BaseM, the H_b range
        internal struct LiftParams
        {
            internal float Top0, Top1, Hi0, Hi1, Base0, Base1, HbLo, HbHi;

            // the kernel's uniforms _LiftTop (Top0, Top1, Hi0, Hi1) and _LiftBase (Base0, Base1, HbLo, HbHi)
            internal float[] Packed() { return new[] { Top0, Top1, Hi0, Hi1, Base0, Base1, HbLo, HbHi }; }
        }

        internal static LiftParams Params(FieldType[] types, float hbLo, float hbHi)
        {
            if (types == null || types.Length < 2) throw new ArgumentException("the S0 field has two types (Cu, Sc)", "types");
            return new LiftParams
            {
                Top0 = types[0].TopM, Top1 = types[1].TopM, Hi0 = types[0].TopM + 0.5f * types[0].BandM, Hi1 = types[1].TopM + 0.5f * types[1].BandM,
                Base0 = types[0].BaseM, Base1 = types[1].BaseM, HbLo = Math.Max(hbLo, TerrainTransform.MinBlendDepthM),
                HbHi = Math.Max(Math.Max(hbHi, hbLo), TerrainTransform.MinBlendDepthM),
            };
        }

        // The game's H_b range on a body: H_b = StubBlendDepthM(types, h_eff at the camera, s_v) (BL depth max(0, max TopM - h_eff) + 1 km
        // Earth-eq / s_v): smallest with the BL depth 0, largest at the body's lowest h_eff.
        internal static void HbRange(FieldType[] types, float hEffMin, double sv, out float lo, out float hi)
        {
            lo = (float)TerrainTransform.BlendDepthM(0.0, sv);
            hi = VerticalMap.StubBlendDepthM(types, hEffMin, sv);
        }

        // The lift of every level from the weather chain w's texels (Cover / Height, the same layout and N) and this chain's terrain.
        // D-GF-28: with a second chain w2 (the front the bake is mixed with) the deltas run over both states (the kernel's union; null: w).
        internal void BakeLift(FieldChainRead w, LiftParams p, FieldChainRead w2 = null)
        {
            if (w == null) throw new ArgumentNullException("w");
            if (w.N != N) throw new ArgumentException("the weather chain has another N", "w");
            if (w2 == null) w2 = w;
            if (w2.N != N) throw new ArgumentException("the weather chain has another N", "w2");
            for (int l = 0; l < Levels; l++)
            {
                int s = Side(l), lv = l;
                FieldParallel.For(0, 6 * s, row =>
                {
                    int f = row / s, j = row % s;
                    for (int i = 0; i < s; i++)
                    {
                        float sp;
                        float v = LiftTexel(w.Cover[lv], w.Height[lv], w2.Cover[lv], w2.Height[lv], Terrain[lv], s, f, i, j, p, out sp);
                        if (lv > 0)
                        {
                            v = Math.Max(v, Children(Lift[lv - 1], s * 2, f, i, j));
                            sp = Math.Max(sp, Children(Spread[lv - 1], s * 2, f, i, j));
                        }
                        Lift[lv][(f * s + j) * s + i] = HalfPrecision.ToBits(v);
                        Spread[lv][(f * s + j) * s + i] = HalfPrecision.ToBits(sp);
                    }
                });
            }
            float max = 0f, smax = 0f;
            foreach (ushort b in Lift[Levels - 1]) max = Math.Max(max, HalfPrecision.FromBits(b));
            foreach (ushort b in Spread[Levels - 1]) smax = Math.Max(smax, HalfPrecision.FromBits(b));
            LiftMaxM = max;
            SpreadMaxM = smax;
        }

        // the kernel's formula at texel (f, i, j) of a level of side s (float, the GPU's operations in its order); spread the types' offset
        // spread S (D-GF-28: max(dMax1 - dMin0, dMax0 - dMin1) where both types hold cloud among the texels, padded)
        internal static float LiftTexel(ushort[] cover, ushort[] height, ushort[] cover2, ushort[] height2, ushort[] terrain, int s, int f, int i,
            int j, LiftParams p)
        {
            float sp;
            return LiftTexel(cover, height, cover2, height2, terrain, s, f, i, j, p, out sp);
        }

        internal static float LiftTexel(ushort[] cover, ushort[] height, ushort[] cover2, ushort[] height2, ushort[] terrain, int s, int f, int i,
            int j, LiftParams p, out float spread)
        {
            float heMax = -1e30f, dlMax = -1e30f;
            float dMax0 = -1e30f, dMin0 = 1e30f, dMax1 = -1e30f, dMin1 = 1e30f;
            for (int dj = -1; dj <= 1; dj++)
            for (int di = -1; di <= 1; di++)
            {
                int ii = Math.Max(0, Math.Min(s - 1, i + di)), jj = Math.Max(0, Math.Min(s - 1, j + dj));
                int k = (f * s + jj) * s + ii;
                heMax = Math.Max(heMax, HalfPrecision.FromBits(terrain[2 * k]));
                dlMax = Math.Max(dlMax, HalfPrecision.FromBits(terrain[2 * k + 1]));
                LiftAdd(cover, height, k, p, ref dMax0, ref dMin0, ref dMax1, ref dMin1);
                LiftAdd(cover2, height2, k, p, ref dMax0, ref dMin0, ref dMax1, ref dMin1);
            }
            float lift = 0f;
            if (dMax0 > -1e29f) lift = Math.Max(lift, TypeLift(p.Top0, p.Hi0, dMax0, dMin0, heMax, dlMax, p.HbLo, p.HbHi));
            if (dMax1 > -1e29f) lift = Math.Max(lift, TypeLift(p.Top1, p.Hi1, dMax1, dMin1, heMax, dlMax, p.HbLo, p.HbHi));
            spread = dMax0 > -1e29f && dMax1 > -1e29f ? Math.Max(0f, Math.Max(dMax1 - dMin0, dMax0 - dMin1)) * LiftPad + LiftPadM : 0f;
            return lift > 0f ? lift * LiftPad + LiftPadM : 0f;
        }

        // one state's texel k into the deltas' max / min (twin LiftAdd)
        private static void LiftAdd(ushort[] cover, ushort[] height, int k, LiftParams p, ref float dMax0, ref float dMin0, ref float dMax1,
            ref float dMin1)
        {
            float c0 = HalfPrecision.FromBits(cover[4 * k]), c1 = HalfPrecision.FromBits(cover[4 * k + 1]);
            if (c0 > 0f)
            {
                float d = HalfPrecision.FromBits(height[4 * k]) / c0 - p.Base0;
                dMax0 = Math.Max(dMax0, d);
                dMin0 = Math.Min(dMin0, d);
            }
            if (c1 > 0f)
            {
                float d = HalfPrecision.FromBits(height[4 * k + 1]) / c1 - p.Base1;
                dMax1 = Math.Max(dMax1, d);
                dMin1 = Math.Min(dMin1, d);
            }
        }

        // THE INPUTS AND SHIFTS OF ONE TEXEL'S OWN LIFT (the player's parity diagnosis; the same operations as LiftTexel / TypeLift): per
        // type t whether it holds cloud (Has), its deltas' max / min, the largest |height / cover| among its texels (Q), its shift
        // dMax + max(0, Delta max) bTop and its unpadded lift; the texels' h_eff max and Delta max; the divisor H_b of bTop.
        internal struct LiftTrace
        {
            internal bool Has0, Has1;
            internal float DMax0, DMin0, DMax1, DMin1, Q0, Q1, HeMax, DlMax, Shift0, Shift1, Raw0, Raw1, Hb0, Hb1;
        }

        internal static LiftTrace Trace(ushort[] cover, ushort[] height, ushort[] cover2, ushort[] height2, ushort[] terrain, int s, int f, int i,
            int j, LiftParams p)
        {
            var t = new LiftTrace { HeMax = -1e30f, DlMax = -1e30f, DMax0 = -1e30f, DMin0 = 1e30f, DMax1 = -1e30f, DMin1 = 1e30f };
            for (int dj = -1; dj <= 1; dj++)
            for (int di = -1; di <= 1; di++)
            {
                int ii = Math.Max(0, Math.Min(s - 1, i + di)), jj = Math.Max(0, Math.Min(s - 1, j + dj));
                int k = (f * s + jj) * s + ii;
                t.HeMax = Math.Max(t.HeMax, HalfPrecision.FromBits(terrain[2 * k]));
                t.DlMax = Math.Max(t.DlMax, HalfPrecision.FromBits(terrain[2 * k + 1]));
                LiftAdd(cover, height, k, p, ref t.DMax0, ref t.DMin0, ref t.DMax1, ref t.DMin1);
                LiftAdd(cover2, height2, k, p, ref t.DMax0, ref t.DMin0, ref t.DMax1, ref t.DMin1);
                foreach (ushort[][] st in new[] { new[] { cover, height }, new[] { cover2, height2 } })
                {
                    float c0 = HalfPrecision.FromBits(st[0][4 * k]), c1 = HalfPrecision.FromBits(st[0][4 * k + 1]);
                    if (c0 > 0f) t.Q0 = Math.Max(t.Q0, Math.Abs(HalfPrecision.FromBits(st[1][4 * k]) / c0));
                    if (c1 > 0f) t.Q1 = Math.Max(t.Q1, Math.Abs(HalfPrecision.FromBits(st[1][4 * k + 1]) / c1));
                }
            }
            t.Has0 = t.DMax0 > -1e29f;
            t.Has1 = t.DMax1 > -1e29f;
            if (t.Has0) t.Shift0 = TypeShift(p.Hi0, t.DMax0, t.DMin0, t.HeMax, t.DlMax, p.HbLo, p.HbHi, out t.Hb0);
            if (t.Has1) t.Shift1 = TypeShift(p.Hi1, t.DMax1, t.DMin1, t.HeMax, t.DlMax, p.HbLo, p.HbHi, out t.Hb1);
            t.Raw0 = t.Has0 ? TypeLift(p.Top0, p.Hi0, t.DMax0, t.DMin0, t.HeMax, t.DlMax, p.HbLo, p.HbHi) : 0f;
            t.Raw1 = t.Has1 ? TypeLift(p.Top1, p.Hi1, t.DMax1, t.DMin1, t.HeMax, t.DlMax, p.HbLo, p.HbHi) : 0f;
            return t;
        }

        // TypeLift's shift and the divisor it used
        private static float TypeShift(float hi, float dMax, float dMin, float heMax, float dlMax, float hbLo, float hbHi, out float hb)
        {
            float x = hi + dMin - heMax;
            hb = x >= 0f ? hbHi : hbLo;
            float bTop = Math.Min(1f, Math.Max(0f, 1f - x / hb));
            return dMax + Math.Max(0f, dlMax) * bTop;
        }

        private static float TypeLift(float top, float hi, float dMax, float dMin, float heMax, float dlMax, float hbLo, float hbHi)
        {
            // b <= 1 for any cloud material (D-GF-29; twin of the kernel's saturate): TypeShift
            float hb;
            float shift = TypeShift(hi, dMax, dMin, heMax, dlMax, hbLo, hbHi, out hb);
            return shift > 0f ? (hi - top) + shift : 0f;
        }

        private static float Children(ushort[] below, int sb, int f, int i, int j)
        {
            float m = 0f;
            for (int dj = 0; dj < 2; dj++)
            for (int di = 0; di < 2; di++)
                m = Math.Max(m, HalfPrecision.FromBits(below[(f * sb + 2 * j + dj) * sb + 2 * i + di]));
            return m;
        }

        // ---------------------------------------------------------------- the reads (r: the weather chain's frame and filter emulation)

        // h_eff and Delta at chart (x, y) and footprint wF: trilinear at lambda (twin FieldTerrainAt)
        internal void Sample(FieldChainRead r, float x, float y, float wF, out float hEff, out float delta)
        {
            float u, v;
            int face;
            r.Uvw(x, y, out u, out v, out face);
            float lam = FieldChainRead.ReadLevel(r.Lambda(wF));
            int l0 = (int)Math.Floor(lam);
            float fl = r.WeightBits > 0 ? WaveletNoiseTile.Quantise(lam - l0, r.WeightBits, r.WeightRound) : lam - l0;
            hEff = 0f;
            delta = 0f;
            Bilinear(r, l0, face, u, v, 1f - fl, ref hEff, ref delta);
            if (fl > 0f && l0 + 1 < Levels) Bilinear(r, l0 + 1, face, u, v, fl, ref hEff, ref delta);
        }

        private void Bilinear(FieldChainRead r, int l, int face, float u, float v, float weight, ref float he, ref float dl)
        {
            int s = Side(l);
            float gx = u * s - 0.5f, gy = v * s - 0.5f;
            int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
            float fx = WaveletNoiseTile.Quantise(gx - i0, r.WeightBits, r.WeightRound), fy = WaveletNoiseTile.Quantise(gy - j0, r.WeightBits, r.WeightRound);
            ushort[] t = Terrain[l];
            for (int dj = 0; dj < 2; dj++)
            for (int di = 0; di < 2; di++)
            {
                int i = Math.Max(0, Math.Min(s - 1, i0 + di)), j = Math.Max(0, Math.Min(s - 1, j0 + dj));
                float w = weight * (di == 0 ? 1f - fx : fx) * (dj == 0 ? 1f - fy : fy);
                int k = ((face * s + j) * s + i) * 2;
                he += w * HalfPrecision.FromBits(t[k]);
                dl += w * HalfPrecision.FromBits(t[k + 1]);
            }
        }

        // the ranges of h_eff (lo2[0], hi2[0]) and Delta ([1]) over the four texels of every level l0 .. l1 (twin FieldChainBound's terrain)
        internal void Range(FieldChainRead r, float x, float y, int l0, int l1, float[] lo2, float[] hi2)
        {
            float u, v;
            int face;
            r.Uvw(x, y, out u, out v, out face);
            lo2[0] = lo2[1] = 1e30f;
            hi2[0] = hi2[1] = -1e30f;
            for (int l = l0; l <= l1; l++)
            {
                int s = Side(l);
                int i0 = (int)Math.Floor(u * s - 0.5f), j0 = (int)Math.Floor(v * s - 0.5f);
                for (int k = 0; k < 4; k++)
                {
                    int i = Math.Max(0, Math.Min(s - 1, i0 + (k & 1))), j = Math.Max(0, Math.Min(s - 1, j0 + (k >> 1)));
                    int at = ((face * s + j) * s + i) * 2;
                    for (int c = 0; c < 2; c++)
                    {
                        float h = HalfPrecision.FromBits(Terrain[l][at + c]);
                        lo2[c] = Math.Min(lo2[c], h);
                        hi2[c] = Math.Max(hi2[c], h);
                    }
                }
            }
        }

        // The lift max chain at level l around chart (x, y) (twin FieldLiftBlock): the largest lift of the 2 x 2 texels around the point and
        // the distance (m at R, a lower bound) the point can move and stay inside their area (at least half a level-l texel).
        internal float LiftBlock(FieldChainRead r, float x, float y, int l, out float marginM)
        {
            float u, v;
            int face;
            r.Uvw(x, y, out u, out v, out face);
            int s = Side(l);
            float gx = u * s - 0.5f, gy = v * s - 0.5f;
            int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
            float fx = gx - i0, fy = gy - j0;
            float m = 0f;
            for (int k = 0; k < 4; k++)
            {
                int i = Math.Max(0, Math.Min(s - 1, i0 + (k & 1))), j = Math.Max(0, Math.Min(s - 1, j0 + (k >> 1)));
                m = Math.Max(m, HalfPrecision.FromBits(Lift[l][(face * s + j) * s + i]));
            }
            float t = Math.Min(Math.Min(fx + 0.5f, 1.5f - fx), Math.Min(fy + 0.5f, 1.5f - fy));
            marginM = t * (1 << l) * WalkTexelM(r);
            return m;
        }

        // the walk's metres per level-0 texel (a lower bound over the face and its gutter, at R): _FsChainSize.z / FaceMetricLow x MetricLow
        internal static float WalkTexelM(FieldChainRead r)
        {
            return r.TexelLowM * WalkMetric;
        }

        // MetricLow / FieldChainRead.FaceMetricLow, as the shader's literal (twin FS_LIFT_METRIC)
        internal const float WalkMetric = 0.785642f;
    }
}
