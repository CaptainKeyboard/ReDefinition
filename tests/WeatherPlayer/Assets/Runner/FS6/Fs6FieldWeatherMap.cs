using System;
using ReDefinition.Atmospheres.DensityField;

namespace ReDefinition.WeatherPlayer.Fs6
{
    // FROZEN FS6 COPY (player-only, for the reproducible scene fs6-field): src/Atmospheres/DensityField/FieldWeatherMap.cs as of 2026-12-06 (the FS6
    // product state at the FS6 freeze); changed: the namespace and the added using of ReDefinition.Atmospheres.DensityField (CellularNoise).
    // FS7 changes the product code; the product file is the source.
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
        // in body metres: the Cu cover is multiplied by M = clamp(1 + MesoAmplitude S, 0.15, 1.9), S = (1 - ws) x OPEN CELLS: cover on the
        // walls of an irregular cellular pattern, empty centres (F2 - F1 of the Worley distances; OpenCellWall); ws a 40 km regime field, so
        // the cells hold whole regions and the rest of the field is unorganised (M = 1). Off (false) in FS1's frozen scene.
        // FS5 (4): the STREETS term (a 4 km cosine across the wind with a 2 rad fbm phase warp, stored in the 1 km map: 4 texels per period)
        // is REMOVED: it was the fingerprint / whorl moire at limb, orbit_slant and the orbit edges (FS4-CHECK 3). Streets come later in the
        // field (wind-aligned heap anisotropy at ~1 km), not in the map.
        internal const float MesoAmplitude = 0.7f, RegimeCellM = 40000f;

        // FS4 (6) OPEN CELLS (FS3-CHECK 4: the stratified 12 km honeycomb was too regular). Cell size from Wood and Hartmann 2006 (J. Climate
        // 19, 1748-1764, section 5b, p. 1759): "the MCC aspect ratio (lambda1 : z_i) is typically in the range from 30:1 to 40:1 and is quite
        // insensitive to whether the MCC type is open or closed" (lambda1 the spectral peak, the approximate cell diameter, section 2d).
        // Scaling (Claude): the aspect ratio applied to the stub's BODY boundary-layer depth, the Cu layer top (466 m + 2 x 284 m reference,
        // StubI1) / s_v 3.0 = 345 m, so cells span 30 x 345 m = 10.35 km to 40 x 345 m = 13.8 km (sqrt of the mean cell area). The C10 rule
        // (ScaleSheet.OrganisedLengthM, reference length / s_h) would give 30-40 x 1.03 km / 10.6 = 2.9-3.9 km, which the 1 km map texel
        // cannot resolve; the stub keeps the aspect-ratio scaling.
        // Point process: a jittered lattice of CellLatticeM with each point kept with probability CellKeep (a smooth size field, 60 km), so the
        // local mean spacing is CellLatticeM / sqrt(keep), from CellSizeMinM (keep 0.9) to CellSizeMaxM (keep 0.506); the thinning makes the
        // point set less regular than one point per cell. The Worley input is domain-warped (fbm, CellWarpCells of a lattice cell). Walls:
        // width WallWidthMean x [0.5, 1.5] of the local cell size in F2 - F1 (a 6 km field, so it varies along each wall), broken where an
        // 8 km field falls low (about a fifth of the wall length). WallWidthMean 0.45 (old 0.35, no breaks) keeps the mean wall share of the
        // old pattern (Claude's estimate for a hexagonal cell: 0.29 both).
        internal const float MesoBoundaryLayerM = 345f, CellAspectMin = 30f, CellAspectMax = 40f;
        internal const float CellSizeMinM = CellAspectMin * MesoBoundaryLayerM, CellSizeMaxM = CellAspectMax * MesoBoundaryLayerM;
        internal const float CellKeepMax = 0.9f;
        internal static readonly float CellLatticeM = CellSizeMinM * (float)Math.Sqrt(CellKeepMax);
        internal static readonly float CellKeepMin = (CellLatticeM / CellSizeMaxM) * (CellLatticeM / CellSizeMaxM);
        internal const float CellSizeFieldM = 60000f, CellWarpCells = 0.3f, CellWarpWaveCells = 1.5f;
        internal const float WallWidthMean = 0.45f, WallWidthWaveM = 6000f, WallBreakWaveM = 8000f, WallBreakLo = -0.40f, WallBreakHi = -0.20f;

        // FS5 (8b) CLOSED CELLS IN THE DECK (FS4-CHECK 3: the deck was a flat, textureless painted ellipse; the mesoscale multiplied the Cu
        // background only). The same cellular pattern and code as the open cells (OpenCellWall: the same point process, sizes, warp and
        // broken walls), with the opposite sense: closed MCC are cloud-filled cells with thinner / clearer edges, open MCC cloudy walls
        // around clear centres (the common description, as in Wood and Hartmann 2006, J. Climate 19, 1748-1764; that wording known, not
        // re-read in FS5), with the same aspect ratio (W&H section 5b, p. 1759, read 2026-12-05: "quite insensitive to whether the MCC type
        // is open or closed"), so the sourced cell size of FS4 (6) holds for the deck too. The deck cover is multiplied by 1 - DeckWallDepth x wall, wall
        // computed with the wall width scaled by DeckWallWidthScale (narrow edges). Values (Claude): edges 0.35 x the open walls' width
        // (about 0.16 of the cell size, 1.6-2.2 km at the 1 km map texel), cover on the edges down by 0.45 (0.95 -> 0.52). Off: FS4's deck.
        internal const float DeckWallWidthScale = 0.35f, DeckWallDepth = 0.45f;

        // MEASUREMENT ONLY (ExploreCoverRegressionByFs5Change): fs4Streets paints FS4's streets term in the regime field's street regions
        // (FS4's Mesoscale, constants below), so the CPU can compare the FS4 map's Cu cover with the FS5 one. Not the product.
        internal const float Fs4StreetSpacingM = 4000f, Fs4StreetTowardDeg = 70f;

        internal static FieldWeatherMap Build(int size = DefaultSize, float texelM = DefaultTexelM, bool mesoscale = false, bool deckCells = false,
            bool fs4Streets = false)
        {
            var rgba = new byte[size * size * 4];
            float x0 = -0.5f * size * texelM, y0 = x0;
            for (int j = 0; j < size; j++)
            for (int i = 0; i < size; i++)
            {
                // texel centre
                float x = x0 + (i + 0.5f) * texelM, y = y0 + (j + 0.5f) * texelM;
                float cu, sc, wx, wy;
                Paint(x, y, out cu, out sc, out wx, out wy, mesoscale, deckCells, fs4Streets);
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
        // deckCells (FS5 (8b)): the deck's closed-cell modulation (DeckCells).
        internal static void Paint(float x, float y, out float cu, out float sc, out float wx, out float wy, bool mesoscale = false,
            bool deckCells = false, bool fs4Streets = false)
        {
            cu = CuBackground + CuVariation * Fbm(x, y, 32000f, Seed);
            if (mesoscale) cu *= Mesoscale(x, y, fs4Streets);
            float edge = EdgeNoiseM * Fbm(x, y, 8000f, Seed + 11u);
            float dh = (float)Math.Sqrt((x - HighX) * (x - HighX) + (y - HighY) * (y - HighY)) - HighR + edge;
            float mh = 1f - Smooth(-0.5f * EdgeWidthM, 0.5f * EdgeWidthM, dh);
            cu += (CuHigh - cu) * mh;
            float ex = (x - DeckX) / DeckA, ey = (y - DeckY) / DeckB;
            float dd = ((float)Math.Sqrt(ex * ex + ey * ey) - 1f) * Math.Min(DeckA, DeckB) + edge;
            float md = 1f - Smooth(-0.5f * EdgeWidthM, 0.5f * EdgeWidthM, dd);
            sc = ScDeck * md;
            if (deckCells && md > 0f) sc *= DeckCells(x, y);
            cu *= 1f - md;
            cu = Clamp01(cu);
            wx = Math.Max(-1f, Math.Min(1f, Fbm(x, y, WarpCellM, Seed + 23u)));
            wy = Math.Max(-1f, Math.Min(1f, Fbm(x, y, WarpCellM, Seed + 37u)));
        }

        // The mesoscale multiplier M at a point (mean about 1).
        internal static float Mesoscale(float x, float y, bool fs4Streets = false)
        {
            long cellId;
            float widthFactor, open, gap;
            float wall = OpenCellWall(x, y, out cellId, out widthFactor, out open, out gap);
            float cells = 2f * wall - 1f;
            // the regime weight of FS3 / FS4 (ws was the streets' share); the former street regions are unorganised now (FS5 (4))
            float ws = Smooth(-0.3f, 0.3f, Fbm(x, y, RegimeCellM, Seed + 59u));
            float s = (1f - ws) * cells;
            if (fs4Streets)
            {
                double a = Fs4StreetTowardDeg * Math.PI / 180.0;
                float ux = (float)Math.Sin(a), uy = (float)Math.Cos(a);
                float across = -uy * x + ux * y, along = ux * x + uy * y;
                float phase = 2f * (float)Math.PI * across / Fs4StreetSpacingM + 2.0f * Fbm(x, y, 3f * Fs4StreetSpacingM, Seed + 51u);
                s += ws * (float)Math.Cos(phase) * (0.6f + 0.4f * Fbm(along, across, 2.5f * Fs4StreetSpacingM, Seed + 53u));
            }
            return Math.Max(0.15f, Math.Min(1.9f, 1f + MesoAmplitude * s));
        }

        // The closed-cell multiplier of the deck cover at a point: 1 inside the cells, 1 - DeckWallDepth on unbroken edges.
        internal static float DeckCells(float x, float y)
        {
            long cellId;
            float widthFactor, open, gap;
            float wall = OpenCellWall(x, y, out cellId, out widthFactor, out open, out gap, DeckWallWidthScale);
            return 1f - DeckWallDepth * wall;
        }

        // The open-cell wall value in [0, 1] at (x, y) (1 on an unbroken wall line, 0 in the cell centres and the breaks). cellId: the
        // lattice index (i << 32 | j) of the nearest kept point (the cell the point belongs to); widthFactor: the wall width in F2 - F1 in
        // units of the local cell size; open: the break mask (0 broken, 1 intact); gap: F2 - F1 in units of the local cell size (0 on the
        // wall line). widthScale (FS5 (8b)): scales the wall width (1 = the open cells; DeckWallWidthScale for the deck's closed-cell edges).
        internal static float OpenCellWall(float x, float y, out long cellId, out float widthFactor, out float open, out float gap,
            float widthScale = 1f)
        {
            float warpM = CellWarpWaveCells * CellLatticeM;
            float qx = x / CellLatticeM + CellWarpCells * Fbm(x, y, warpM, Seed + 61u);
            float qy = y / CellLatticeM + CellWarpCells * Fbm(x, y, warpM, Seed + 67u);
            float f1, f2;
            CellPoints(qx, qy, out f1, out f2, out cellId);
            float localCells = 1f / (float)Math.Sqrt(CellKeep(qx, qy));   // the local mean point spacing in lattice cells
            gap = (f2 - f1) / localCells;
            widthFactor = widthScale * WallWidthMean * (0.5f + Smooth(-0.5f, 0.5f, Fbm(x, y, WallWidthWaveM, Seed + 71u)));
            open = Smooth(WallBreakLo, WallBreakHi, Fbm(x, y, WallBreakWaveM, Seed + 73u));
            return open * (1f - Smooth(0f, widthFactor, gap));
        }

        // The keep probability of a lattice point at lattice coordinates (qx, qy): the size field, one octave of value noise at CellSizeFieldM.
        private static float CellKeep(float qx, float qy)
        {
            float s = Smooth(-0.4f, 0.4f, ValueNoise(qx * CellLatticeM, qy * CellLatticeM, CellSizeFieldM, Seed + 79u));
            return CellKeepMax - (CellKeepMax - CellKeepMin) * s;
        }

        // F1, F2 (lattice units) to the kept jittered points around (qx, qy) and the id of the nearest. The 5 x 5 neighbourhood first, then
        // whole rings until F2 <= r (every unsearched point is at least r lattice cells away), so F1 and F2 are exact.
        private static void CellPoints(float qx, float qy, out float f1, out float f2, out long id)
        {
            int ci = (int)Math.Floor(qx), cj = (int)Math.Floor(qy);
            float d1 = float.MaxValue, d2 = float.MaxValue;
            long best = 0;
            for (int dj = -2; dj <= 2; dj++)
            for (int di = -2; di <= 2; di++)
                CellPoint(ci + di, cj + dj, qx, qy, ref d1, ref d2, ref best);
            for (int r = 3; r <= 8 && d2 > (r - 1) * (r - 1); r++)
            for (int dj = -r; dj <= r; dj++)
            for (int di = -r; di <= r; di += (dj == -r || dj == r) ? 1 : 2 * r)
                CellPoint(ci + di, cj + dj, qx, qy, ref d1, ref d2, ref best);
            f1 = (float)Math.Sqrt(d1);
            f2 = (float)Math.Sqrt(d2);
            id = best;
        }

        private static void CellPoint(int i, int j, float qx, float qy, ref float d1, ref float d2, ref long best)
        {
            uint seed = Seed + 57u;
            float px = i + CellularNoise.Hash(seed, i, j, 0, 1u), py = j + CellularNoise.Hash(seed, i, j, 0, 2u);
            float d = (px - qx) * (px - qx) + (py - qy) * (py - qy);
            if (d >= d2 || CellularNoise.Hash(seed, i, j, 0, 3u) >= CellKeep(px, py))
                return;   // farther than F2 (cannot change F1, F2), or thinned out
            if (d < d1)
            {
                d2 = d1;
                d1 = d;
                best = ((long)i << 32) | (uint)j;
            }
            else if (d < d2) d2 = d;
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
            float fx = ReDefinition.Atmospheres.FieldQuery.WaveletNoiseTile.Quantise(gx - i0, WeightBits, WeightRound);
            float fy = ReDefinition.Atmospheres.FieldQuery.WaveletNoiseTile.Quantise(gy - j0, WeightBits, WeightRound);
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
