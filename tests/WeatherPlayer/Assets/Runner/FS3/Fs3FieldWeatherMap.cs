using System;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.FieldQuery;

namespace ReDefinition.WeatherPlayer.Fs3
{
    // FROZEN FS3 COPY (player-only, for the reproducible scene fs3-field): src/Atmospheres/DensityField/FieldWeatherMap.cs as of the FS3 run
    // (run 2, player build 2026-12-05 19:28, run 19:31-19:48), recovered from the session's edit history; changed:
    // the namespace and the qualified Quantise calls. FS3's mesoscale (open cells: one jittered Worley lattice of CellSizeM); FS4 reworked
    // the open cells; the product code is the src file.
    //
    // THE FS1 STUB WEATHER MAP ("stub", scaffolding like P03's painted I1; never an acceptance cell, T1/T0 verdict or M2): a 2D map in the
    // place's local chart (x east, y north, metres; StubPlace.ToLocal) that STEERS the density field (D-FIELD-1: weather objects steer the
    // field, they are not drawn). RGBA8, bilinear, clamped (outside: the edge texels):
    //   R  Cu projected cover target [0, 1]   G  Sc cover target [0, 1]   B, A  domain-warp vector x, y in [-1, 1] (x WarpAmplitudeM).
    // Layout (Claude, FS1 task "Cu ~30 % + an Sc deck + one region of higher cover so merging is visible"): a fair-weather Cu field of cover
    // 0.30 with +-0.05 mesoscale variation everywhere; a region of higher Cu cover 0.70 centred at (12, 6) km, radius 9 km; a stratocumulus
    // deck of cover 0.95 (Cu 0 inside) centred at (40, -6) km with semi-axes 22 x 14 km; both edges perturbed by 1.5 km and smoothed over
    // 3 km. The warp is a smooth non-periodic vector field (wavelengths 4-16 km): it moves the noise tiles' pattern by up to
    // WarpAmplitudeM so their periods do not repeat visibly from orbit (domain warping against tiling).
    internal sealed class FieldWeatherMap
    {
        internal const int DefaultSize = 1024;
        internal const float DefaultTexelM = 1000f;
        internal const float CuBackground = 0.30f, CuVariation = 0.05f, CuHigh = 0.70f, ScDeck = 0.95f;
        internal const float HighX = 12000f, HighY = 6000f, HighR = 9000f;
        internal const float DeckX = 40000f, DeckY = -6000f, DeckA = 22000f, DeckB = 14000f;
        internal const float EdgeNoiseM = 1500f, EdgeWidthM = 3000f;
        // Warp amplitude and largest wavelength (Claude; FS1 phase 1: 150 m at 16 km left a 0.52 correlation at the tile period).
        internal const float WarpAmplitudeM = 300f, WarpCellM = 8000f;
        internal const uint Seed = 0x46533157u; // "FS1W"

        internal readonly int Nx, Ny;
        internal readonly float TexelM, OriginXM, OriginYM;
        internal readonly byte[] Rgba;   // row-major, x fastest

        private FieldWeatherMap(int nx, int ny, float texelM, float x0, float y0, byte[] rgba)
        {
            Nx = nx;
            Ny = ny;
            TexelM = texelM;
            OriginXM = x0;
            OriginYM = y0;
            Rgba = rgba;
        }

        // FS3 MESOSCALE ORGANISATION of the Cu cover (S0-PLAN FS3 (4): orbit must read as a cloud field). Stub scaffolding, Claude's numbers,
        // in body metres: the Cu cover is multiplied by M = clamp(1 + MesoAmplitude S, 0.15, 1.9), S a regime mix of
        //   STREETS: rolls along the Cu band's wind (toward 70 deg), spacing StreetSpacingM, the cross-wind phase warped and the rolls broken
        //            along the wind (cloud streets of the convective boundary layer; spacing a few times the layer depth: Etling and Brown 1993,
        //            Boundary-Layer Meteorology 65, 215-248, a review; from memory, not re-read);
        //   OPEN CELLS: cover on the walls of a jittered cellular pattern of CellSizeM, empty centres (F2 - F1 of the Worley distances);
        // weighted by a 40 km regime field, so streets and cells hold whole regions as in real fields. Off (false) in FS1's frozen scene.
        internal const float MesoAmplitude = 0.7f, StreetSpacingM = 4000f, CellSizeM = 12000f, RegimeCellM = 40000f, StreetTowardDeg = 70f;

        internal static FieldWeatherMap Build(int size = DefaultSize, float texelM = DefaultTexelM, bool mesoscale = false)
        {
            var rgba = new byte[size * size * 4];
            float x0 = -0.5f * size * texelM, y0 = x0;
            for (int j = 0; j < size; j++)
            for (int i = 0; i < size; i++)
            {
                // texel centre
                float x = x0 + (i + 0.5f) * texelM, y = y0 + (j + 0.5f) * texelM;
                float cu, sc, wx, wy;
                Paint(x, y, out cu, out sc, out wx, out wy, mesoscale);
                int k = (j * size + i) * 4;
                rgba[k] = Byte(cu);
                rgba[k + 1] = Byte(sc);
                rgba[k + 2] = Byte(0.5f * wx + 0.5f);
                rgba[k + 3] = Byte(0.5f * wy + 0.5f);
            }
            return new FieldWeatherMap(size, size, texelM, x0, y0, rgba);
        }

        // The painted values at a point (before byte storage).
        // mesoscale: the FS3 organisation multiplies the background Cu field only (the high region and the deck keep their covers).
        internal static void Paint(float x, float y, out float cu, out float sc, out float wx, out float wy, bool mesoscale = false)
        {
            cu = CuBackground + CuVariation * Fbm(x, y, 32000f, Seed);
            if (mesoscale) cu *= Mesoscale(x, y);
            float edge = EdgeNoiseM * Fbm(x, y, 8000f, Seed + 11u);
            float dh = (float)Math.Sqrt((x - HighX) * (x - HighX) + (y - HighY) * (y - HighY)) - HighR + edge;
            float mh = 1f - Smooth(-0.5f * EdgeWidthM, 0.5f * EdgeWidthM, dh);
            cu += (CuHigh - cu) * mh;
            float ex = (x - DeckX) / DeckA, ey = (y - DeckY) / DeckB;
            float dd = ((float)Math.Sqrt(ex * ex + ey * ey) - 1f) * Math.Min(DeckA, DeckB) + edge;
            float md = 1f - Smooth(-0.5f * EdgeWidthM, 0.5f * EdgeWidthM, dd);
            sc = ScDeck * md;
            cu *= 1f - md;
            cu = Clamp01(cu);
            wx = Math.Max(-1f, Math.Min(1f, Fbm(x, y, WarpCellM, Seed + 23u)));
            wy = Math.Max(-1f, Math.Min(1f, Fbm(x, y, WarpCellM, Seed + 37u)));
        }

        // The mesoscale multiplier M at a point (mean about 1).
        internal static float Mesoscale(float x, float y)
        {
            double a = StreetTowardDeg * Math.PI / 180.0;
            float ux = (float)Math.Sin(a), uy = (float)Math.Cos(a);   // along the wind (east, north)
            float across = -uy * x + ux * y, along = ux * x + uy * y;
            float phase = 2f * (float)Math.PI * across / StreetSpacingM + 2.0f * Fbm(x, y, 3f * StreetSpacingM, Seed + 51u);
            float streets = (float)Math.Cos(phase) * (0.6f + 0.4f * Fbm(along, across, 2.5f * StreetSpacingM, Seed + 53u));
            float f1, f2;
            Worley(x, y, CellSizeM, Seed + 57u, out f1, out f2);
            float wall = 1f - Smooth(0f, 0.35f * CellSizeM, f2 - f1);
            float cells = 2f * wall - 1f;
            float ws = Smooth(-0.3f, 0.3f, Fbm(x, y, RegimeCellM, Seed + 59u));
            float s = ws * streets + (1f - ws) * cells;
            return Math.Max(0.15f, Math.Min(1.9f, 1f + MesoAmplitude * s));
        }

        // The two smallest distances to jittered feature points (one per cell of cellM, 3 x 3 neighbourhood).
        private static void Worley(float x, float y, float cellM, uint seed, out float f1, out float f2)
        {
            int ci = (int)Math.Floor(x / cellM), cj = (int)Math.Floor(y / cellM);
            f1 = float.MaxValue;
            f2 = float.MaxValue;
            for (int dj = -1; dj <= 1; dj++)
            for (int di = -1; di <= 1; di++)
            {
                int i = ci + di, j = cj + dj;
                float px = (i + CellularNoise.Hash(seed, i, j, 0, 1u)) * cellM, py = (j + CellularNoise.Hash(seed, i, j, 0, 2u)) * cellM;
                float d = (float)Math.Sqrt((px - x) * (px - x) + (py - y) * (py - y));
                if (d < f1)
                {
                    f2 = f1;
                    f1 = d;
                }
                else if (d < f2) f2 = d;
            }
        }

        private static byte Byte(float v)
        {
            return (byte)Math.Floor(Clamp01(v) * 255f + 0.5f);
        }

        private static float Clamp01(float v)
        {
            return v < 0f ? 0f : (v > 1f ? 1f : v);
        }

        private static float Smooth(float a, float b, float x)
        {
            float t = Clamp01((x - a) / (b - a));
            return t * t * (3f - 2f * t);
        }

        // Smooth value noise (hashed lattice values in [-1, 1], quintic interpolation; Perlin 2002's fade) and a 3-octave sum, roughly in
        // [-1, 1], largest wavelength `cellM`.
        internal static float ValueNoise(float x, float y, float cellM, uint seed)
        {
            float gx = x / cellM, gy = y / cellM;
            int i = (int)Math.Floor(gx), j = (int)Math.Floor(gy);
            float tx = gx - i, ty = gy - j;
            float fx = tx * tx * tx * (tx * (tx * 6f - 15f) + 10f), fy = ty * ty * ty * (ty * (ty * 6f - 15f) + 10f);
            float a = 2f * CellularNoise.Hash(seed, i, j, 0, 0u) - 1f, b = 2f * CellularNoise.Hash(seed, i + 1, j, 0, 0u) - 1f;
            float c = 2f * CellularNoise.Hash(seed, i, j + 1, 0, 0u) - 1f, d = 2f * CellularNoise.Hash(seed, i + 1, j + 1, 0, 0u) - 1f;
            return a + (b - a) * fx + (c - a) * fy + (a - b - c + d) * fx * fy;
        }

        internal static float Fbm(float x, float y, float cellM, uint seed)
        {
            return (ValueNoise(x, y, cellM, seed) + 0.5f * ValueNoise(x, y, 0.5f * cellM, seed + 1u) + 0.25f * ValueNoise(x, y, 0.25f * cellM, seed + 2u)) / 1.2f;
        }

        // Bilinear read of the stored bytes (texel centres at (i + 1/2) texel, clamped), the GPU sampler's float twin: r g b a in [0, 1].
        // GPU filter emulation (WaveletNoiseTile.Quantise; 0 = exact, the default).
        internal int WeightBits;
        internal bool WeightRound = true;

        internal void Sample(float x, float y, float[] out4)
        {
            float gx = (x - OriginXM) / TexelM - 0.5f, gy = (y - OriginYM) / TexelM - 0.5f;
            int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
            float fx = WaveletNoiseTile.Quantise(gx - i0, WeightBits, WeightRound);
            float fy = WaveletNoiseTile.Quantise(gy - j0, WeightBits, WeightRound);
            for (int c = 0; c < 4; c++)
                out4[c] = 0f;
            for (int dj = 0; dj < 2; dj++)
            for (int di = 0; di < 2; di++)
            {
                int i = Math.Max(0, Math.Min(Nx - 1, i0 + di)), j = Math.Max(0, Math.Min(Ny - 1, j0 + dj));
                float w = (di == 0 ? 1f - fx : fx) * (dj == 0 ? 1f - fy : fy);
                int k = (j * Nx + i) * 4;
                for (int c = 0; c < 4; c++)
                    out4[c] += w * (Rgba[k + c] / 255f);
            }
        }

        // The bilinear cell around (x, y): the largest cover of each type over its four texels (an upper bound of the bilinear cover anywhere
        // in the cell) and the horizontal distance to the cell's nearest edge (texel-centre grid). The clear-distance bound uses these
        // (FS1-PLAUSIBILITY 2: a cover + margin at the sample was not a bound at the deck and high-region edges).
        internal void CellBound(float x, float y, out float cuMax, out float scMax, out float edgeM)
        {
            float gx = (x - OriginXM) / TexelM - 0.5f, gy = (y - OriginYM) / TexelM - 0.5f;
            int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
            cuMax = 0f;
            scMax = 0f;
            for (int dj = 0; dj < 2; dj++)
            for (int di = 0; di < 2; di++)
            {
                int i = Math.Max(0, Math.Min(Nx - 1, i0 + di)), j = Math.Max(0, Math.Min(Ny - 1, j0 + dj));
                int k = (j * Nx + i) * 4;
                cuMax = Math.Max(cuMax, Rgba[k] / 255f);
                scMax = Math.Max(scMax, Rgba[k + 1] / 255f);
            }
            float fx = gx - i0, fy = gy - j0;
            edgeM = TexelM * Math.Min(Math.Min(fx, 1f - fx), Math.Min(fy, 1f - fy));
        }

        // The cloud-free distance (m, horizontal) when the bilinear cell around (x, y) holds no cover of any type: the distance to the cell's
        // nearest edge (texel-centre grid); 0 otherwise (FieldClearDistance's map part).
        internal float ClearCellDistance(float x, float y)
        {
            float gx = (x - OriginXM) / TexelM - 0.5f, gy = (y - OriginYM) / TexelM - 0.5f;
            int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
            for (int dj = 0; dj < 2; dj++)
            for (int di = 0; di < 2; di++)
            {
                int i = Math.Max(0, Math.Min(Nx - 1, i0 + di)), j = Math.Max(0, Math.Min(Ny - 1, j0 + dj));
                int k = (j * Nx + i) * 4;
                if (Rgba[k] != 0 || Rgba[k + 1] != 0)
                    return 0f;
            }
            float fx = gx - i0, fy = gy - j0;
            return TexelM * Math.Min(Math.Min(fx, 1f - fx), Math.Min(fy, 1f - fy));
        }
    }
}
