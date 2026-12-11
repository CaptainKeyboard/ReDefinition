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
    // four channels per texel, stored as halves (the GPU's _FsVert, RGBAHalf, bilinear; the twin reads the same halves with the map's filter
    // weight emulation):
    //   R  delta_0: the Cu type's base offset (m): the type's I1 base at the texel minus the type's BaseM (FieldType)
    //   G  delta_1: the Sc type's base offset (m)
    //   B  h_eff (m, P1's effective ground)
    //   A  Delta = h_real - h_eff (m; h_real the real ground, the sea surface 0 on sea texels)
    // and one blend depth H_b (m) for the map (P2-v4 4.T: BL depth + 1 km Earth-eq / s_v).
    // A SAMPLE at real height z of type t is evaluated at the TYPE FRAME height z_t = TerrainTransform.Inverse(z, h_eff, Delta, H_b) - delta_t
    // (the type's constant layer [BaseM, TopM] then lies at the interpolated base in the effective column, carried onto the real terrain);
    // below the real ground (TerrainTransform.Rock) the density is 0 ("inside rock F3 sets density 0"). The vertical filter's ground in the
    // type frame is h_eff - delta_t.
    // THE LIGHT VOLUME'S FRAME is type 0's: z_v = Inverse(z) - delta_0 (FrameZ / RealZ); the slab of type 1 is widened by the map's spread of
    // delta_1 - delta_0 (SpreadLoM / SpreadHiM; 0 for the stub, whose two types share one offset).
    // Choices of P17 (the plan leaves them open; P17-REPORT): one H_b per map (the stub's BL depth; per texel from I1 with P20); the stub's base
    // offsets delta_t = h_eff - ground (low clouds above the local effective ground, P3-v4 2.4 / D10); h_real = max(height, 0) on an ocean
    // body's sea texels.
    internal sealed class FieldVerticalMap
    {
        internal const int Types = 2, Channels = 4;
        internal const int ChH = 2, ChD = 3;

        internal readonly int Nx, Ny;
        internal readonly float TexelM, OriginXM, OriginYM;
        // RGBA halves per texel, row-major, x fastest (the GPU's texels)
        internal readonly ushort[] Half;
        // the same values decoded (the twin's reads)
        private readonly float[] v;
        internal readonly float BlendDepthM;
        // min / max over the texels of delta_1 - delta_0 (the light volume's widening for type 1)
        internal readonly float SpreadLoM, SpreadHiM;
        // the GPU filter's weight emulation (FieldWeatherMap's: 0 exact, DensityFieldSlice.SetFilterEmulation sets it)
        internal int WeightBits;
        internal bool WeightRound = true;
        // what the map was built from (log line)
        internal readonly string Note;

        internal FieldVerticalMap(int nx, int ny, float texelM, float x0, float y0, float[] values, float blendDepthM, string note)
        {
            if (values == null || values.Length != nx * ny * Channels)
                throw new ArgumentException("a vertical map holds " + Channels + " values per texel", "values");
            Nx = nx;
            Ny = ny;
            TexelM = texelM;
            OriginXM = x0;
            OriginYM = y0;
            BlendDepthM = blendDepthM;
            Note = note ?? "";
            Half = new ushort[values.Length];
            v = new float[values.Length];
            float lo = float.MaxValue, hi = float.MinValue;
            for (int i = 0; i < values.Length; i++)
            {
                Half[i] = HalfPrecision.ToBits(values[i]);
                v[i] = HalfPrecision.FromBits(Half[i]);
            }
            for (int i = 0; i < nx * ny; i++)
            {
                float s = v[i * Channels + 1] - v[i * Channels];
                lo = Math.Min(lo, s);
                hi = Math.Max(hi, s);
            }
            SpreadLoM = Math.Min(lo, 0f);
            SpreadHiM = Math.Max(hi, 0f);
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
            return new FieldVerticalMap(grid.Nx, grid.Ny, grid.TexelM, grid.OriginXM, grid.OriginYM, vals, blendDepthM, "identity");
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
                "two-base test map (type " + type + ": " + dA + " / " + dB + " m at x " + edgeXM + " m)");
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
                "terrain (P11 raster, bilinear on the L0 cube; stub base offsets h_eff - " + groundM + " m)");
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

        // The light volume's frame (type 0's) at (x, y): z_v = Inverse(z) - delta_0, and back.
        internal float FrameZ(float x, float y, float zReal)
        {
            var s = new float[Channels];
            Sample(x, y, s);
            return TerrainTransform.Inverse(zReal, s[ChH], s[ChD], BlendDepthM) - s[0];
        }

        internal float RealZ(float x, float y, float zFrame)
        {
            var s = new float[Channels];
            Sample(x, y, s);
            return TerrainTransform.Forward(zFrame + s[0], s[ChH], s[ChD], BlendDepthM);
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
