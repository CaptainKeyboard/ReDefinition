using System;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.WeatherState;

// Namespace DensityField.Terrain (not DensityField): FieldTables' key hashes the statics of every type in the field's own namespace; the
// vertical map does not enter the tables' calibration (they are calibrated in the type frame), so it stays out of the key.
namespace ReDefinition.Atmospheres.DensityField.Terrain
{
    // S0 P17 THE FIELD'S VERTICAL MAP (S0-PLAN P17 "Varying cloud base between I1 texels: the field's per-type profile reads the base
    // interpolated per sample" and "terrain transform on P11's cached raster"; P2-v4 4.T; P3-v4 2.4 "Heights through F2's terrain transform
    // twin on P1's h_eff"). On the weather map's grid (the same texels, origin and size as FieldWeatherMap, so a map cell is one cell of both),
    // four channels per texel, stored as halves (the CPU twin's map; since GPF-1 the GPU reads the terrain chain and the weather chain's
    // base offsets instead; the twin reads the halves with the map's filter weight emulation):
    //   R  delta_0: the Cu type's base offset (m): the type's I1 base at the texel minus the type's BaseM (FieldType)
    //   G  delta_1: the Sc type's base offset (m)
    //   B  h_eff (m, P1's effective ground)
    //   A  Delta = h_real - h_eff (m; h_real the real ground, the sea surface 0 on sea texels)
    // and one blend depth H_b (m) for the map (P2-v4 4.T: BL depth + 1 km Earth-eq / s_v).
    // A SAMPLE at real height z of type t is evaluated at the TYPE FRAME height z_t = TerrainTransform.Inverse(z, h_eff, Delta, H_b) - delta_t
    // (the type's constant layer [BaseM, TopM] then lies at the interpolated base in the effective column, carried onto the real terrain);
    // below the real ground (TerrainTransform.Rock) the density is 0 ("inside rock F3 sets density 0"). The vertical filter's ground in the
    // type frame is h_eff - delta_t.
    // THE LIGHT VOLUME'S FRAME (S0 P20 R3) follows the layer that holds the cloud: z_v = Inverse(z) - the cover-weighted offset of the types
    // (FrameOffset, FrameZ / RealZ; type 0's delta_0 before R3 and without Covers); each type's slab is widened by its range of
    // delta_t - frame offset where it holds cloud (FrameLoM / FrameHiM; 0 for the stub, whose two types share one offset). SpreadLoM /
    // SpreadHiM stay the map's spread of delta_1 - delta_0.
    // Choices of P17 (the plan leaves them open; P17-REPORT): one H_b per map (the stub's BL depth; per texel from I1 with P20); the stub's base
    // offsets delta_t = h_eff - ground (low clouds above the local effective ground, P3-v4 2.4 / D10); h_real = max(height, 0) on an ocean
    // body's sea texels.
    internal sealed class FieldVerticalMap
    {
        internal const int Types = 2, Channels = 4;
        internal const int ChH = 2, ChD = 3;

        internal readonly int Nx, Ny;
        internal readonly float TexelM;
        // the rect (fixed at the build; GPF-1: the field's terrain and base offsets come from the chains, not from a moved map)
        internal float OriginXM { get; private set; }
        internal float OriginYM { get; private set; }
        // RGBA halves per texel, row-major, x fastest (the GPU's texels)
        internal readonly ushort[] Half;
        // the same values decoded (the twin's reads)
        private readonly float[] v;
        // BlendDepthM, SpreadLoM / SpreadHiM and Note are set once (Fill, at the build)
        internal float BlendDepthM { get; private set; }
        // min / max over the texels of delta_1 - delta_0 (the light volume's widening for type 1)
        internal float SpreadLoM { get; private set; }
        internal float SpreadHiM { get; private set; }
        // the GPU filter's weight emulation (FieldWeatherMap's: 0 exact, DensityFieldSlice.SetFilterEmulation sets it)
        internal int WeightBits;
        internal bool WeightRound = true;
        // what the map was built from (log line)
        internal string Note { get; private set; }

        internal FieldVerticalMap(int nx, int ny, float texelM, float x0, float y0, float[] values, float blendDepthM, string note)
        {
            if (values == null || values.Length != nx * ny * Channels)
                throw new ArgumentException("a vertical map holds " + Channels + " values per texel", "values");
            Nx = nx;
            Ny = ny;
            TexelM = texelM;
            OriginXM = x0;
            OriginYM = y0;
            Half = new ushort[values.Length];
            v = new float[values.Length];
            Fill(values, blendDepthM, note);
        }

        // Whether this map lies on the grid of the weather map (the same texels, origin and size).
        internal bool SameGrid(FieldWeatherMap grid)
        {
            return grid != null && Nx == grid.Nx && Ny == grid.Ny && TexelM == grid.TexelM && OriginXM == grid.OriginXM && OriginYM == grid.OriginYM;
        }

        private void Fill(float[] values, float blendDepthM, string note)
        {
            BlendDepthM = blendDepthM;
            Note = note ?? "";
            float lo = float.MaxValue, hi = float.MinValue;
            for (int i = 0; i < values.Length; i++)
            {
                Half[i] = HalfPrecision.ToBits(values[i]);
                v[i] = HalfPrecision.FromBits(Half[i]);
            }
            for (int i = 0; i < Nx * Ny; i++)
            {
                float s = v[i * Channels + 1] - v[i * Channels];
                lo = Math.Min(lo, s);
                hi = Math.Max(hi, s);
            }
            SpreadLoM = Math.Min(lo, 0f);
            SpreadHiM = Math.Max(hi, 0f);
            ComputeFrameSpreads();
        }

        // ---------------------------------------------------------------- the light volume's frame (S0 P20 R3)
        //
        // THE FRAME FOLLOWS THE LAYER THAT HOLDS THE CLOUD (FIELD-I1-R3-REPORT 2): the frame offset at (x, y) is the cover-weighted mean of the
        // types' offsets, (c_0 delta_0 + c_1 delta_1) / (c_0 + c_1) with c_t the weather map's bilinear covers (R, G), and delta_0 where both are
        // 0. Before, the frame was type 0's alone: where only the deck held cloud (the Ns core of D-P20-4, whose deck base rises from the Sc
        // 600 to the Ns 900 ref m) the deck slid through the light volume's slices by delta_1 - delta_0 and the slices' interpolation error,
        // periodic in that slide, drew one ring per slice height (k20 orbit_slant). Cu-only and stub columns keep the old frame (c_1 = 0, or
        // delta_1 = delta_0). GPU twin CloudDensityField.cginc FieldFrameOffset. Without Covers (FrameWith not called): type 0's frame.

        // the weather map whose covers weight the frame (the map on this map's grid that the GPU binds as _FsMap)
        internal FieldWeatherMap Covers { get; private set; }

        // per type the range of (delta_t - frame offset) over the map where the type can hold cloud: the light volume's widening (ShellRange)
        private readonly float[] frameLo = new float[Types], frameHi = new float[Types];

        internal float FrameLoM(int type)
        {
            return frameLo[type];
        }

        internal float FrameHiM(int type)
        {
            return frameHi[type];
        }

        // Weights the frame by the covers of `covers` (the same grid; its R, G written before).
        internal FieldVerticalMap FrameWith(FieldWeatherMap covers)
        {
            if (covers != null && !SameGrid(covers)) throw new ArgumentException("the covers' map lies on another grid", "covers");
            Covers = covers;
            ComputeFrameSpreads();
            return this;
        }

        // The frame offset at (x, y) from the sample s (Sample's channels) and the covers there (c4: a 4-float scratch, filled here).
        internal float FrameOffset(float x, float y, float[] s, float[] c4)
        {
            if (Covers == null) return s[0];
            Covers.Sample(x, y, c4);
            float sum = c4[0] + c4[1];
            return sum > 0f ? (c4[0] * s[0] + c4[1] * s[1]) / sum : s[0];
        }

        // Without covers: type 0 at offset 0, type 1 at delta_1 - delta_0. With covers, per bilinear cell (its four texels; the border cells
        // clamp): a type whose cover is 0 on all four holds no cloud there; else (delta_t - frame) = u_t (delta_t - delta_o) with u_t the
        // other type's weight, a convex mix of the corners' weights (the corners with cover; 0 for type 0, 1 for type 1 where none has), and
        // (delta_t - delta_o) bilinear, within its corners' range: the product lies within the four products of those ranges' ends.
        private void ComputeFrameSpreads()
        {
            if (Covers == null)
            {
                frameLo[0] = 0f;
                frameHi[0] = 0f;
                frameLo[1] = SpreadLoM;
                frameHi[1] = SpreadHiM;
                return;
            }
            byte[] rgba = Covers.Rgba;
            var lo = new float[Types];
            var hi = new float[Types];
            int ci = Math.Max(1, Nx - 1), cj = Math.Max(1, Ny - 1);
            for (int j = 0; j < cj; j++)
            for (int i = 0; i < ci; i++)
            {
                for (int t = 0; t < Types; t++)
                {
                    bool any = false;
                    float uLo = float.MaxValue, uHi = float.MinValue, dLo = float.MaxValue, dHi = float.MinValue;
                    bool weighted = false;
                    for (int q = 0; q < 4; q++)
                    {
                        int ii = Math.Min(Nx - 1, i + (q & 1)), jj = Math.Min(Ny - 1, j + (q >> 1));
                        int k = jj * Nx + ii;
                        float c0 = rgba[4 * k] / 255f, c1 = rgba[4 * k + 1] / 255f;
                        if ((t == 0 ? c0 : c1) > 0f) any = true;
                        float d = v[k * Channels + t] - v[k * Channels + 1 - t];
                        dLo = Math.Min(dLo, d);
                        dHi = Math.Max(dHi, d);
                        float sum = c0 + c1;
                        if (sum > 0f)
                        {
                            float u = (t == 0 ? c1 : c0) / sum;
                            uLo = Math.Min(uLo, u);
                            uHi = Math.Max(uHi, u);
                            weighted = true;
                        }
                    }
                    if (!any) continue;
                    if (!weighted)
                    {
                        uLo = uHi = t == 0 ? 0f : 1f;
                    }
                    float p0 = uLo * dLo, p1 = uLo * dHi, p2 = uHi * dLo, p3 = uHi * dHi;
                    lo[t] = Math.Min(lo[t], Math.Min(Math.Min(p0, p1), Math.Min(p2, p3)));
                    hi[t] = Math.Max(hi[t], Math.Max(Math.Max(p0, p1), Math.Max(p2, p3)));
                }
            }
            for (int t = 0; t < Types; t++)
            {
                frameLo[t] = lo[t];
                frameHi[t] = hi[t];
            }
        }

        internal static float[] NewValues(FieldWeatherMap grid)
        {
            return new float[grid.Nx * grid.Ny * Channels];
        }

        // The identity: no base offset, no relief; h_eff = the field's ground (its vertical filter's ground stays GroundM).
        internal static FieldVerticalMap Identity(FieldWeatherMap grid, float groundM, float blendDepthM)
        {
            float[] vals = NewValues(grid);
            for (int i = 0; i < grid.Nx * grid.Ny; i++) vals[i * Channels + ChH] = groundM;
            return new FieldVerticalMap(grid.Nx, grid.Ny, grid.TexelM, grid.OriginXM, grid.OriginYM, vals, blendDepthM, "identity").FrameWith(grid);
        }

        // THE TWO-BASE MAP (P17's test input): type `type`'s base offset dA on the texels whose centre lies west of edgeX and dB east of it;
        // the other type 0; flat ground at groundM. Between the two texel columns next to the edge the bilinear read ramps from dA to dB over
        // one texel.
        internal static FieldVerticalMap TwoBase(FieldWeatherMap grid, int type, float dA, float dB, float edgeXM, float groundM, float blendDepthM)
        {
            float[] vals = NewValues(grid);
            for (int j = 0; j < grid.Ny; j++)
            for (int i = 0; i < grid.Nx; i++)
            {
                int k = (j * grid.Nx + i) * Channels;
                float x = grid.OriginXM + (i + 0.5f) * grid.TexelM;
                vals[k + type] = x < edgeXM ? dA : dB;
                vals[k + ChH] = groundM;
            }
            return new FieldVerticalMap(grid.Nx, grid.Ny, grid.TexelM, grid.OriginXM, grid.OriginYM, vals, blendDepthM,
                "two-base test map (type " + type + ": " + dA + " / " + dB + " m at x " + edgeXM + " m)").FrameWith(grid);
        }

        // THE STUB'S MAP ON P11'S RASTER (the game host's worker; P17): at every map texel centre (chart x east, y north about the place,
        // equirectangular: lat = lat0 + y / R, lon = lon0 + x / (R cos lat0), the march chart's inverse) h_real and h_eff bilinear on the L0
        // cube (L0CubeSampler); h_real = max(height, 0) on an ocean body (the sea surface); both types' base offset h_eff - groundM (the
        // stub's low clouds over the local effective ground).
        internal static FieldVerticalMap FromTerrain(FieldWeatherMap grid, float[] heights, float[] hEff, bool ocean, double lat0Deg, double lon0Deg,
            double radiusM, float groundM, float blendDepthM)
        {
            if (heights == null || hEff == null)
                throw new ArgumentNullException(heights == null ? "heights" : "hEff");
            float[] realGround = heights;
            if (ocean)
            {
                realGround = new float[heights.Length];
                for (int i = 0; i < heights.Length; i++) realGround[i] = Math.Max(heights[i], 0f);
            }
            float[] vals = NewValues(grid);
            double cosLat = Math.Cos(lat0Deg * Math.PI / 180.0);
            int nx = grid.Nx;
            FieldParallel.For(0, grid.Ny, j =>
            {
                double y = grid.OriginYM + (j + 0.5) * grid.TexelM;
                for (int i = 0; i < nx; i++)
                {
                    double x = grid.OriginXM + (i + 0.5) * grid.TexelM;
                    double lat = lat0Deg + y / radiusM * 180.0 / Math.PI;
                    double lon = lon0Deg + x / (radiusM * cosLat) * 180.0 / Math.PI;
                    lon = (lon + 540.0) % 360.0 - 180.0;
                    double hr = L0CubeSampler.Bilinear(realGround, lat, lon), he = L0CubeSampler.Bilinear(hEff, lat, lon);
                    int k = (j * nx + i) * Channels;
                    float d = (float)he - groundM;
                    vals[k] = d;
                    vals[k + 1] = d;
                    vals[k + ChH] = (float)he;
                    vals[k + ChD] = (float)(hr - he);
                }
            });
            return new FieldVerticalMap(grid.Nx, grid.Ny, grid.TexelM, grid.OriginXM, grid.OriginYM, vals, blendDepthM,
                "terrain (P11 raster, bilinear on the L0 cube; stub base offsets h_eff - " + groundM + " m)").FrameWith(grid);
        }

        // The stub's blend depth: P2-v4 4.T H_b = BL depth + 1 km Earth-eq / s_v, the BL depth the stub's rule (StubI1: "the genus layer top"):
        // the highest type top above the ground.
        internal static float StubBlendDepthM(FieldType[] types, float groundM, double sv)
        {
            float bl = 0f;
            foreach (FieldType t in types) bl = Math.Max(bl, t.TopM - groundM);
            return (float)TerrainTransform.BlendDepthM(bl, sv);
        }

        internal float Value(int i, int j, int ch)
        {
            i = Math.Max(0, Math.Min(Nx - 1, i));
            j = Math.Max(0, Math.Min(Ny - 1, j));
            return v[(j * Nx + i) * Channels + ch];
        }

        // Bilinear read (texel centres at (i + 1/2) texel, clamped), the GPU sampler's twin: delta_0, delta_1, h_eff, Delta.
        internal void Sample(float x, float y, float[] out4)
        {
            float gx = (x - OriginXM) / TexelM - 0.5f, gy = (y - OriginYM) / TexelM - 0.5f;
            int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
            float fx = WaveletNoiseTile.Quantise(gx - i0, WeightBits, WeightRound);
            float fy = WaveletNoiseTile.Quantise(gy - j0, WeightBits, WeightRound);
            for (int c = 0; c < Channels; c++)
                out4[c] = 0f;
            for (int dj = 0; dj < 2; dj++)
            for (int di = 0; di < 2; di++)
            {
                int i = Math.Max(0, Math.Min(Nx - 1, i0 + di)), j = Math.Max(0, Math.Min(Ny - 1, j0 + dj));
                float w = (di == 0 ? 1f - fx : fx) * (dj == 0 ? 1f - fy : fy);
                int k = (j * Nx + i) * Channels;
                for (int c = 0; c < Channels; c++)
                    out4[c] += w * v[k + c];
            }
        }

        // The smallest and largest value of each channel over the bilinear cell's four texels (the GPU's Gather; FieldWeatherMap.CellBound's
        // cell).
        internal void CellRange(float x, float y, float[] lo4, float[] hi4)
        {
            float gx = (x - OriginXM) / TexelM - 0.5f, gy = (y - OriginYM) / TexelM - 0.5f;
            int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
            for (int c = 0; c < Channels; c++)
            {
                lo4[c] = float.MaxValue;
                hi4[c] = float.MinValue;
            }
            for (int dj = 0; dj < 2; dj++)
            for (int di = 0; di < 2; di++)
            {
                int i = Math.Max(0, Math.Min(Nx - 1, i0 + di)), j = Math.Max(0, Math.Min(Ny - 1, j0 + dj));
                int k = (j * Nx + i) * Channels;
                for (int c = 0; c < Channels; c++)
                {
                    lo4[c] = Math.Min(lo4[c], v[k + c]);
                    hi4[c] = Math.Max(hi4[c], v[k + c]);
                }
            }
        }

        // CellRange plus, per type, the cell minimum of the per-texel (delta_t - h_eff) (the material bound's b at the slab top).
        internal void CellRange(float x, float y, float[] lo4, float[] hi4, float[] dhMin)
        {
            CellRange(x, y, lo4, hi4);
            float gx = (x - OriginXM) / TexelM - 0.5f, gy = (y - OriginYM) / TexelM - 0.5f;
            int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
            for (int t = 0; t < Types; t++)
            {
                float m = float.MaxValue;
                for (int dj = 0; dj < 2; dj++)
                for (int di = 0; di < 2; di++)
                    m = Math.Min(m, Value(i0 + di, j0 + dj, t) - Value(i0 + di, j0 + dj, ChH));
                dhMin[t] = m;
            }
        }

        // The real interval that holds type t's MATERIAL (no rock points) of its type-frame slab [lo, hi] anywhere in the cell
        // (TerrainTransform.MaterialBound; the clear distance's bound, twin TtMaterialBound).
        internal void MaterialSlab(int t, float[] lo4, float[] hi4, float[] dhMin, float lo, float hi, out float rLo, out float rHi)
        {
            TerrainTransform.MaterialBound(lo, hi, lo4[t], hi4[t], lo4[ChH], hi4[ChH], lo4[ChD], hi4[ChD], dhMin[t], BlendDepthM, out rLo, out rHi);
        }

        // The real interval that holds type t's type-frame slab [lo, hi] anywhere in the cell of the ranges (CellRange's).
        internal void RealSlab(int t, float[] lo4, float[] hi4, float lo, float hi, out float rLo, out float rHi)
        {
            TerrainTransform.SlabBound(lo, hi, lo4[t], hi4[t], lo4[ChH], hi4[ChH], lo4[ChD], hi4[ChD], BlendDepthM, out rLo, out rHi);
        }

        // The real interval of the type-frame slab [lo, hi] of type t over the whole map (the march shell; every cell's bound).
        internal void RealRange(int t, float lo, float hi, out float rLo, out float rHi)
        {
            rLo = float.MaxValue;
            rHi = float.MinValue;
            var lo4 = new float[Channels];
            var hi4 = new float[Channels];
            for (int j = 0; j < Ny; j++)
            for (int i = 0; i < Nx; i++)
            {
                for (int c = 0; c < Channels; c++)
                {
                    float a = v[(j * Nx + i) * Channels + c];
                    float b = Value(i + 1, j, c), d = Value(i, j + 1, c), e = Value(i + 1, j + 1, c);
                    lo4[c] = Math.Min(Math.Min(a, b), Math.Min(d, e));
                    hi4[c] = Math.Max(Math.Max(a, b), Math.Max(d, e));
                }
                float l, h;
                RealSlab(t, lo4, hi4, lo, hi, out l, out h);
                rLo = Math.Min(rLo, l);
                rHi = Math.Max(rHi, h);
            }
        }

        // The type-t frame height of the real height z at the sample's channels s (Sample's): Inverse - delta_t; rock: below the real ground.
        internal float TypeZ(float[] s, int t, float z, out bool rock)
        {
            rock = TerrainTransform.Rock(z, s[ChH], s[ChD]);
            return TerrainTransform.Inverse(z, s[ChH], s[ChD], BlendDepthM) - s[t];
        }

        // The light volume's frame at (x, y): z_v = Inverse(z) - the frame offset (FrameOffset: the cover-weighted type offset; type 0's
        // without Covers), and back. (P17-CHECK F9: per-thread buffers, no allocation per call.)
        [ThreadStatic] private static float[] frameBuf;
        [ThreadStatic] private static float[] coverBuf;

        // GF-BLOCKS (D-GF-51): footM the frame's footprint (m) on the chains (twin CloudDensityField.cginc FieldFrameAtFoot): 0 the level-0
        // read; the light volume's cascade c lays its columns in the frame at its fill footprint (FieldLightVolume.FillFootM) and stores that
        // frame per column (FieldLightVolume.ColumnFrame). Without the chain (the map's own frame) footM has no effect.
        internal float FrameZ(float x, float y, float zReal, float footM = 0f)
        {
            float h, d, off;
            Frame(x, y, footM, out h, out d, out off);
            return FrameZOf(h, d, off, zReal);
        }

        // The frame at (x, y) and footprint footM as its three numbers (h_eff, Delta, the frame offset; twin FsFrame of FieldFrameAtFoot).
        internal void Frame(float x, float y, float footM, out float hEff, out float dReal, out float off)
        {
            float[] s = frameBuf ?? (frameBuf = new float[Channels]);
            float[] c = coverBuf ?? (coverBuf = new float[4]);
            SampleFrame(x, y, s, footM);
            hEff = s[ChH];
            dReal = s[ChD];
            off = FrameOffsetOf(x, y, s, c, footM);
        }

        // z_v of the real height z in the frame (h_eff, Delta, off) (twin FieldFrameZOf), and back (twin FieldRealZOf)
        internal float FrameZOf(float hEff, float dReal, float off, float zReal)
        {
            return TerrainTransform.Inverse(zReal, hEff, dReal, BlendDepthM) - off;
        }

        internal float RealZOf(float hEff, float dReal, float off, float zFrame)
        {
            return TerrainTransform.Forward(zFrame + off, hEff, dReal, BlendDepthM);
        }

        // the frame's terrain: GPF-1 item 4 the terrain chain at footprint footM with the chain (twin FieldFrameAtFoot), else this map's
        private void SampleFrame(float x, float y, float[] s, float footM)
        {
            Sample(x, y, s);
            if (Weather != null && Weather.Ground != null) Weather.Ground.Sample(Weather, x, y, footM, out s[ChH], out s[ChD]);
        }

        internal float RealZ(float x, float y, float zFrame, float footM = 0f)
        {
            float h, d, off;
            Frame(x, y, footM, out h, out d, out off);
            return RealZOf(h, d, off, zFrame);
        }

        // GPF-1 THE WEATHER SOURCE OF THE FRAME (DensityFieldSlice.SetWeather; twin CloudDensityField.cginc FieldFrameZ / FieldRealZ): with
        // the chain the covers and deltas are its read at the frame's footprint (FieldWeather(xy, footM)); null: this map's deltas and the
        // Covers map.
        internal Chain.FieldChainRead Weather;

        private float FrameOffsetOf(float x, float y, float[] s, float[] c, float footM)
        {
            if (Weather == null) return FrameOffset(x, y, s, c);
            Weather.Sample(x, y, footM, c);
            float sum = c[0] + c[1];
            return sum > 0f ? (c[0] * c[2] + c[1] * c[3]) / sum : c[2];
        }

        // The share of map texels (and of land texels, Delta != 0) where type t's base (type frame BaseM) lies inside rock (P17-REPORT's
        // consequence of P2-v4 4.T on the stub: "peaks stand through decks").
        internal void BaseInRock(int t, float baseM, out double share, out double landShare)
        {
            int rock = 0, land = 0, landRock = 0;
            for (int i = 0; i < Nx * Ny; i++)
            {
                int k = i * Channels;
                float zr = TerrainTransform.Forward(baseM + v[k + t], v[k + ChH], v[k + ChD], BlendDepthM);
                bool r = TerrainTransform.Rock(zr, v[k + ChH], v[k + ChD]);
                if (r) rock++;
                if (v[k + ChD] != 0f)
                {
                    land++;
                    if (r) landRock++;
                }
            }
            share = rock / (double)(Nx * Ny);
            landShare = land > 0 ? landRock / (double)land : 0.0;
        }
    }
}
