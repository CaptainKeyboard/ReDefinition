using System;

namespace ReDefinition.Atmospheres.DensityField.Stub
{
    // THE STUB WEATHER MAP (test input standing in for the weather system, like P03's painted I1; never an acceptance cell, T1/T0 verdict
    // or M2): a 2D map in the place's local chart (x east, y north, metres; StubPlace.ToLocal) that STEERS the density field (D-FIELD-1:
    // weather objects steer the field, they are not drawn). RGBA8, bilinear, clamped (outside: the edge texels; the warp read wrapped, SampleWrap):
    //   R  Cu projected cover target [0, 1]   G  Sc cover target [0, 1]   B, A  domain-warp vector x, y in [-1, 1] (x WarpAmplitudeM).
    // Layout (own values, for "Cu ~30 % + an Sc layer + one region of higher cover so merging is visible"): a fair-weather Cu field of cover
    // 0.30 with +-0.05 mesoscale variation everywhere; a region of higher Cu cover 0.70 centred at (12, 6) km, radius 9 km; a stratocumulus
    // deck of cover 0.95 (Cu 0 inside) centred at (40, -6) km with semi-axes 22 x 14 km; both edges perturbed over four octaves (10 km to
    // 1.25 km) and ramped over three widths (1 - 4 km, locally 0.5 - 1.5 x) (FS9 (4), EdgeNoise / EdgeRamp); the Cu field runs on under the
    // deck's edge zone. The warp is a smooth vector field (wavelengths 4-16 km), since FS19 periodic with the map's size (FbmPeriodic; read
    // with a repeat sampler at the displaced position, SampleWrap, so it moves with the noise): it moves the noise tiles' pattern by up to
    // WarpAmplitudeM so their periods do not repeat visibly from orbit (domain warping against tiling).
    internal sealed class FieldWeatherMap
    {
        internal const int DefaultSize = 1024;
        internal const float DefaultTexelM = 1000f;
        internal const float CuBackground = 0.30f, CuVariation = 0.05f, CuHigh = 0.70f, ScDeck = 0.95f;
        internal const float HighX = 12000f, HighY = 6000f, HighR = 9000f;
        internal const float DeckX = 40000f, DeckY = -6000f, DeckA = 22000f, DeckB = 14000f;
        internal const float EdgeNoiseM = 1500f, EdgeWidthM = 3000f;
        // Warp amplitude and largest wavelength (own values; 150 m at 16 km left a 0.52 correlation at the tile period).
        internal const float WarpAmplitudeM = 300f, WarpCellM = 8000f;
        internal const uint Seed = 0x46533157u; // "FS1W"

        internal readonly int Nx, Ny;
        internal readonly float TexelM;
        // GF1 (D-GF-1 F3): the map's rect in the chart follows the camera; MoveOrigin changes it (whole texels) and rolls the warp channels
        internal float OriginXM, OriginYM;
        // row-major, x fastest. gf-pkg-6 (D-FPS-9 fix 2b): not readonly: the I1 feed flips it with its CPU back map at a swap
        // (ExchangeBytes); read it anew each time, never keep the array across frames
        internal byte[] Rgba;

        // gf-pkg-6 (APPLY-COST-ANALYSIS fix 2b): the map's bytes become next (same length); returns the old array (main thread only)
        internal byte[] ExchangeBytes(byte[] next)
        {
            if (next == null || next.Length != Rgba.Length) throw new ArgumentException("the map's bytes (" + (next == null ? "null" : next.Length.ToString()) + ")", "next");
            byte[] old = Rgba;
            Rgba = next;
            return old;
        }

        private FieldWeatherMap(int nx, int ny, float texelM, float x0, float y0, byte[] rgba)
        {
            Nx = nx;
            Ny = ny;
            TexelM = texelM;
            OriginXM = x0;
            OriginYM = y0;
            Rgba = rgba;
        }

        // MESOSCALE ORGANISATION of the Cu cover (S0-PLAN FS3 (4): orbit must read as a cloud field). Own values, in body metres: the Cu
        // cover is multiplied by M = clamp(1 + MesoAmplitude S, 0.15, 1.9), S = (1 - ws) x OPEN CELLS: cover on the walls of an irregular
        // cellular pattern, empty centres (F2 - F1 of the Worley distances; OpenCellWall); ws a 40 km regime field, so the cells hold whole
        // regions and the rest of the field is unorganised (M = 1). Off (false) in the frozen fs1 / fs2 scenes. Cloud streets are not in the
        // map (a street term at the 1 km map texel made moire at the far views).
        internal const float MesoAmplitude = 0.7f, RegimeCellM = 40000f;

        // OPEN CELLS (an irregular pattern; a stratified honeycomb is too regular). Cell size from Wood and Hartmann 2006 (J. Climate
        // 19, 1748-1764, section 5b, p. 1759): "the MCC aspect ratio (lambda1 : z_i) is typically in the range from 30:1 to 40:1 and is quite
        // insensitive to whether the MCC type is open or closed" (lambda1 the spectral peak, the approximate cell diameter, section 2d).
        // Scaling (own choice): the aspect ratio applied to the stub's BODY boundary-layer depth, the Cu layer top (466 m + 2 x 284 m reference,
        // StubI1) / s_v 3.0 = 345 m, so cells span 30 x 345 m = 10.35 km to 40 x 345 m = 13.8 km (sqrt of the mean cell area). The C10 rule
        // (ScaleSheet.OrganisedLengthM, reference length / s_h) would give 30-40 x 1.03 km / 10.6 = 2.9-3.9 km, which the 1 km map texel
        // cannot resolve; the stub keeps the aspect-ratio scaling.
        // Point process: a jittered lattice of CellLatticeM with each point kept with probability CellKeep (a smooth size field, 60 km), so the
        // local mean spacing is CellLatticeM / sqrt(keep), from CellSizeMinM (keep 0.9) to CellSizeMaxM (keep 0.506); the thinning makes the
        // point set less regular than one point per cell. The Worley input is domain-warped (fbm, CellWarpCells of a lattice cell). Walls:
        // width WallWidthMean x [0.5, 1.5] of the local cell size in F2 - F1 (a 6 km field, so it varies along each wall), broken where an
        // 8 km field falls low (about a fifth of the wall length). WallWidthMean 0.45 gives a mean wall share of about 0.29 (own estimate
        // for a hexagonal cell).
        internal const float MesoBoundaryLayerM = 345f, CellAspectMin = 30f, CellAspectMax = 40f;
        internal const float CellSizeMinM = CellAspectMin * MesoBoundaryLayerM, CellSizeMaxM = CellAspectMax * MesoBoundaryLayerM;
        internal const float CellKeepMax = 0.9f;
        internal static readonly float CellLatticeM = CellSizeMinM * (float)Math.Sqrt(CellKeepMax);
        internal static readonly float CellKeepMin = (CellLatticeM / CellSizeMaxM) * (CellLatticeM / CellSizeMaxM);
        internal const float CellSizeFieldM = 60000f, CellWarpCells = 0.3f, CellWarpWaveCells = 1.5f;
        internal const float WallWidthMean = 0.45f, WallWidthWaveM = 6000f, WallBreakWaveM = 8000f, WallBreakLo = -0.40f, WallBreakHi = -0.20f;

        // CLOSED CELLS IN THE STRATOCUMULUS LAYER. The same cellular pattern and code as the open cells (OpenCellWall: the same point
        // process, sizes, warp and broken walls), with the opposite sense: closed mesoscale cellular convection (MCC) is cloud-filled cells
        // with thinner / clearer edges, open MCC cloudy walls around clear centres, with the same aspect ratio (Wood and Hartmann 2006,
        // section 5b, p. 1759, read 2026-12-05: "quite insensitive to whether the MCC type is open or closed"), so the cell size above holds
        // for the Sc layer too. The Sc cover is multiplied by 1 - DeckWallDepth x wall, wall computed with the wall width scaled by
        // DeckWallWidthScale (narrow edges). Own values: edges 0.35 x the open walls' width (about 0.16 of the cell size, 1.6-2.2 km at the
        // 1 km map texel), cover on the edges down by 0.45 (0.95 -> 0.52). Off: a uniform Sc cover.
        internal const float DeckWallWidthScale = 0.35f, DeckWallDepth = 0.45f;

        internal static FieldWeatherMap Build(int size = DefaultSize, float texelM = DefaultTexelM, bool mesoscale = false, bool deckCells = false)
        {
            var rgba = new byte[size * size * 4];
            float x0 = -0.5f * size * texelM, y0 = x0;
            for (int j = 0; j < size; j++)
            for (int i = 0; i < size; i++)
            {
                // texel centre
                float x = x0 + (i + 0.5f) * texelM, y = y0 + (j + 0.5f) * texelM;
                float cu, sc, wx, wy;
                Paint(x, y, out cu, out sc, out wx, out wy, mesoscale, deckCells, (double)size * texelM);
                int k = (j * size + i) * 4;
                rgba[k] = Byte(cu);
                rgba[k + 1] = Byte(sc);
                rgba[k + 2] = Byte(0.5f * wx + 0.5f);
                rgba[k + 3] = Byte(0.5f * wy + 0.5f);
            }
            return new FieldWeatherMap(size, size, texelM, x0, y0, rgba);
        }

        // S0 P20 (FieldI1Reader): a map on the same grid with a copy of the bytes (the reader's scratch; the field's own map is written
        // only on the main thread).
        internal FieldWeatherMap Copy()
        {
            return new FieldWeatherMap(Nx, Ny, TexelM, OriginXM, OriginYM, (byte[])Rgba.Clone());
        }

        // GF1 THE RECT MOVES (D-GF-1 F3): the map's origin to (x0, y0), a whole number of texels away. The warp channels (B, A; periodic
        // with the map's size, read with the repeat sampler relative to the origin) are rolled by the same texels, so the warp at every
        // chart point stays the same; R and G are left as they are (the reader rewrites them for the new rect).
        internal void MoveOrigin(float x0, float y0)
        {
            double fi = (x0 - (double)OriginXM) / TexelM, fj = (y0 - (double)OriginYM) / TexelM;
            int di = (int)Math.Round(fi), dj = (int)Math.Round(fj);
            if (Math.Abs(fi - di) > 1e-3 || Math.Abs(fj - dj) > 1e-3)
                throw new ArgumentException("the map's rect moves by whole texels only (" + fi + ", " + fj + ")");
            RollWarp(Rgba, Nx, Ny, di, dj);
            OriginXM = x0;
            OriginYM = y0;
        }

        // The warp bytes (B, A) rolled cyclically: the new texel (i, j) takes the old texel (i + di, j + dj) (mod the map's size).
        internal static void RollWarp(byte[] rgba, int nx, int ny, int di, int dj)
        {
            di = ((di % nx) + nx) % nx;
            dj = ((dj % ny) + ny) % ny;
            if (di == 0 && dj == 0) return;
            var old = new byte[nx * ny * 2];
            for (int k = 0; k < nx * ny; k++)
            {
                old[2 * k] = rgba[4 * k + 2];
                old[2 * k + 1] = rgba[4 * k + 3];
            }
            for (int j = 0; j < ny; j++)
            {
                int sj = (j + dj) % ny;
                for (int i = 0; i < nx; i++)
                {
                    int s = sj * nx + (i + di) % nx, k = j * nx + i;
                    rgba[4 * k + 2] = old[2 * s];
                    rgba[4 * k + 3] = old[2 * s + 1];
                }
            }
        }

        // The painted values at a point (before byte storage).
        // mesoscale: the organisation multiplies the background Cu field only (the high region and the Sc layer keep their covers).
        // deckCells: the Sc layer's closed-cell modulation (DeckCells).
        // warpPeriodM (FS19 (1)): the warp's period, the map's size (0 = the non-periodic FS18 warp)
        internal static void Paint(float x, float y, out float cu, out float sc, out float wx, out float wy, bool mesoscale = false,
            bool deckCells = false, double warpPeriodM = 0.0)
        {
            cu = CuBackground + CuVariation * Fbm(x, y, 32000f, Seed);
            if (mesoscale) cu *= Mesoscale(x, y);
            float edge = EdgeNoise(x, y);
            float dh = (float)Math.Sqrt((x - HighX) * (x - HighX) + (y - HighY) * (y - HighY)) - HighR + edge;
            float mh = EdgeRamp(x, y, dh);
            cu += (CuHigh - cu) * mh;
            float ex = (x - DeckX) / DeckA, ey = (y - DeckY) / DeckB;
            float dd = ((float)Math.Sqrt(ex * ex + ey * ey) - 1f) * Math.Min(DeckA, DeckB) + edge;
            float md = EdgeRamp(x, y, dd);
            sc = ScDeck * md;
            if (deckCells && md > 0f) sc *= DeckCells(x, y);
            // FS9 (4): the Cu field runs on under the deck's edge zone (broken Sc with Cu below and beside it) and gives way only where the
            // deck is nearly closed (FS8: cu *= 1 - md, Cu 0 wherever the deck began)
            cu *= 1f - Smooth(DeckCuFadeLo, DeckCuFadeHi, md);
            cu = Clamp01(cu);
            wx = Math.Max(-1f, Math.Min(1f, FbmPeriodic(x, y, WarpCellM, Seed + 23u, warpPeriodM)));
            wy = Math.Max(-1f, Math.Min(1f, FbmPeriodic(x, y, WarpCellM, Seed + 37u, warpPeriodM)));
        }

        // FS9 (4) EDGES OVER SEVERAL OCTAVES (test input; own values; FS9-CAUSE-FAR C5: one 8 km octave left the outlines smooth and round, one
        // 3 km smoothstep made one texture switch to the other within 3 km). EdgeNoise: the outline's displacement, EdgeOctaves octaves of
        // value noise from EdgeNoiseMaxM (10 km) down by halves (10, 5, 2.5, 1.25 km), amplitude halving per octave, EdgeNoiseM (1.5 km) x
        // the sum (peak about +-2.2 km as the FS8 octave, a fractal outline from km to 10 km). EdgeRamp: the cover share across the outline,
        // the mean of smoothsteps of the octave widths EdgeRampWidthsM (1, 2, 4 km), each width scaled by a local factor 0.5 .. 1.5 from a
        // 20 km noise field, so the transition is sharp in places and spread in others, with a soft tail. Inside the high region and the deck
        // the values are unchanged. EdgeZoneM: the half-width of the zone the outline can move through (the widest ramp's half at factor 1.5
        // plus the noise peak); EdgeWidthM: the FS8 single ramp (kept for the frozen scenes' region test).
        internal const float EdgeNoiseMaxM = 10000f;
        internal const int EdgeOctaves = 4;
        internal static readonly float[] EdgeRampWidthsM = { 1000f, 2000f, 4000f };
        internal const float EdgeWidthFieldM = 20000f;
        // FS10 (5) ORBIT-SCALE OUTLINE (test input; own values, look values delegated): the FS9 octaves (10 .. 1.25 km, peak about +-2.2 km)
        // left the 9 km disc and the 22 x 14 km ellipse round from 100 km; two more octaves of value noise at the
        // lattice cells OrbitOutlineCellsM (20, 12 km) with peak displacements OrbitOutlineAmpM (3.0, 1.8 km) are added to EdgeNoise (a few
        // lobes per outline of 57 km (disc) and about 115 km (ellipse) circumference, the fine octaves on them).
        internal static readonly float[] OrbitOutlineCellsM = { 20000f, 12000f };
        internal static readonly float[] OrbitOutlineAmpM = { 3000f, 1800f };
        internal const float OrbitOutlinePeakM = 4800f;
        internal const float EdgeZoneM = 0.5f * 4000f * 1.5f + EdgeNoiseM * 1.75f / 1.2f + OrbitOutlinePeakM;
        // the deck share md from which the Cu cover under the deck falls to 0 (smoothstep DeckCuFadeLo .. DeckCuFadeHi)
        internal const float DeckCuFadeLo = 0.5f, DeckCuFadeHi = 0.9f;

        internal static float EdgeNoise(float x, float y)
        {
            float sum = 0f, norm = 0f, amp = 1f, cell = EdgeNoiseMaxM;
            for (int k = 0; k < EdgeOctaves; k++)
            {
                sum += amp * ValueNoise(x, y, cell, Seed + 11u + (uint)k);
                norm += amp;
                amp *= 0.5f;
                cell *= 0.5f;
            }
            // the same peak range as the FS8 single-octave Fbm (its weights 1.75 over 1.2)
            float d = EdgeNoiseM * sum / norm * (1.75f / 1.2f);
            // FS10 (5): the orbit-scale octaves (ValueNoise in [-1, 1])
            for (int k = 0; k < OrbitOutlineCellsM.Length; k++)
                d += OrbitOutlineAmpM[k] * ValueNoise(x, y, OrbitOutlineCellsM[k], Seed + 71u + (uint)k);
            return d;
        }

        // Which painted region a point belongs to, from the paint itself (FS10 (5): the outline now moves by up to EdgeZoneM, so a test by
        // distance from the nominal shape keeps too little of the disc): 1 the high Cu region (its share mh >= 0.999), 2 the deck (md >=
        // 0.999), 0 the Cu field (both shares <= 0.001), -1 the edge zones.
        internal static int RegionOf(float x, float y)
        {
            float edge = EdgeNoise(x, y);
            float dh = (float)Math.Sqrt((x - HighX) * (x - HighX) + (y - HighY) * (y - HighY)) - HighR + edge;
            float mh = EdgeRamp(x, y, dh);
            float ex = (x - DeckX) / DeckA, ey = (y - DeckY) / DeckB;
            float dd = ((float)Math.Sqrt(ex * ex + ey * ey) - 1f) * Math.Min(DeckA, DeckB) + edge;
            float md = EdgeRamp(x, y, dd);
            if (mh >= 0.999f && md <= 0.001f) return 1;
            if (md >= 0.999f) return 2;
            if (mh <= 0.001f && md <= 0.001f) return 0;
            return -1;
        }

        // The share inside an outline at the signed distance d (m, < 0 inside): the mean of smoothsteps over the widths EdgeRampWidthsM, each
        // scaled by the local width factor.
        internal static float EdgeRamp(float x, float y, float d)
        {
            float scale = 1f + 0.5f * Math.Max(-1f, Math.Min(1f, 2f * ValueNoise(x, y, EdgeWidthFieldM, Seed + 13u)));
            float s = 0f;
            foreach (float w in EdgeRampWidthsM)
                s += 1f - Smooth(-0.5f * w * scale, 0.5f * w * scale, d);
            return s / EdgeRampWidthsM.Length;
        }

        // The mesoscale multiplier M at a point (mean about 1).
        internal static float Mesoscale(float x, float y)
        {
            long cellId;
            float widthFactor, open, gap;
            float wall = OpenCellWall(x, y, out cellId, out widthFactor, out open, out gap);
            float cells = 2f * wall - 1f;
            // the regime weight ws: where it is high the field is unorganised (M near 1)
            float ws = Smooth(-0.3f, 0.3f, Fbm(x, y, RegimeCellM, Seed + 59u));
            float s = (1f - ws) * cells;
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

        // FS19 (1) THE PERIODIC WARP (FieldAdvectPhase: the warp moves with the noise, so its read is displaced and must wrap): ValueNoise
        // with its lattice index wrapped CENTRED to `cells` per axis (index i for -cells/2 <= i < cells/2, so the map's interior keeps the
        // FS18 values; only the last lattice cell at the map's +x / +y edge, beyond (cells/2 - 1) cellM, changes). cells = 0: not periodic.
        internal static float ValueNoisePeriodic(float x, float y, float cellM, uint seed, int cells)
        {
            float gx = x / cellM, gy = y / cellM;
            int i = (int)Math.Floor(gx), j = (int)Math.Floor(gy);
            float tx = gx - i, ty = gy - j;
            float fx = tx * tx * tx * (tx * (tx * 6f - 15f) + 10f), fy = ty * ty * ty * (ty * (ty * 6f - 15f) + 10f);
            int i1 = WrapCentred(i + 1, cells), j1 = WrapCentred(j + 1, cells);
            i = WrapCentred(i, cells);
            j = WrapCentred(j, cells);
            float a = 2f * CellularNoise.Hash(seed, i, j, 0, 0u) - 1f, b = 2f * CellularNoise.Hash(seed, i1, j, 0, 0u) - 1f;
            float c = 2f * CellularNoise.Hash(seed, i, j1, 0, 0u) - 1f, d = 2f * CellularNoise.Hash(seed, i1, j1, 0, 0u) - 1f;
            return a + (b - a) * fx + (c - a) * fy + (a - b - c + d) * fx * fy;
        }

        internal static int WrapCentred(int i, int cells)
        {
            if (cells <= 0) return i;
            int h = cells / 2, r = (i + h) % cells;
            if (r < 0) r += cells;
            return r - h;
        }

        // The warp's fbm, periodic with periodM when periodM is a multiple of the finest octave's cell (else as Fbm).
        internal static float FbmPeriodic(float x, float y, float cellM, uint seed, double periodM)
        {
            int n0 = PeriodCells(periodM, cellM), n1 = PeriodCells(periodM, 0.5f * cellM), n2 = PeriodCells(periodM, 0.25f * cellM);
            if (n0 == 0 || n1 == 0 || n2 == 0) return Fbm(x, y, cellM, seed);
            return (ValueNoisePeriodic(x, y, cellM, seed, n0) + 0.5f * ValueNoisePeriodic(x, y, 0.5f * cellM, seed + 1u, n1)
                    + 0.25f * ValueNoisePeriodic(x, y, 0.25f * cellM, seed + 2u, n2)) / 1.2f;
        }

        private static int PeriodCells(double periodM, float cellM)
        {
            if (!(periodM > 0.0)) return 0;
            double n = periodM / cellM;
            return Math.Abs(n - Math.Round(n)) < 1e-9 && n >= 2.0 ? (int)Math.Round(n) : 0;
        }

        // FS19 (1): the warp channel's period (m): the map's size when the map is square and its warp was painted periodic, else 0 (the
        // warp read is then not displaced; FieldAdvectPhase.WarpX 0).
        internal double WarpPeriodM
        {
            get
            {
                double p = (double)Nx * TexelM;
                return Nx == Ny && PeriodCells(p, WarpCellM) > 0 && PeriodCells(p, 0.25f * WarpCellM) > 0 ? p : 0.0;
            }
        }

        // FS19 (1) the warp read: bilinear with WRAPPED texel indices (the GPU's repeat sampler on _FsMap); in the map's interior the same
        // arithmetic as Sample.
        internal void SampleWrap(float x, float y, float[] out4)
        {
            float gx = (x - OriginXM) / TexelM - 0.5f, gy = (y - OriginYM) / TexelM - 0.5f;
            int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
            float fx = FieldQuery.WaveletNoiseTile.Quantise(gx - i0, WeightBits, WeightRound);
            float fy = FieldQuery.WaveletNoiseTile.Quantise(gy - j0, WeightBits, WeightRound);
            for (int c = 0; c < 4; c++)
                out4[c] = 0f;
            for (int dj = 0; dj < 2; dj++)
            for (int di = 0; di < 2; di++)
            {
                int i = ((i0 + di) % Nx + Nx) % Nx, j = ((j0 + dj) % Ny + Ny) % Ny;
                float w = (di == 0 ? 1f - fx : fx) * (dj == 0 ? 1f - fy : fy);
                int k = (j * Nx + i) * 4;
                for (int c = 0; c < 4; c++)
                    out4[c] += w * (Rgba[k + c] / 255f);
            }
        }

        // Bilinear read of the stored bytes (texel centres at (i + 1/2) texel, clamped), the GPU sampler's float twin: r g b a in [0, 1].
        // GPU filter emulation (WaveletNoiseTile.Quantise; 0 = exact, the default).
        internal int WeightBits;
        internal bool WeightRound = true;

        internal void Sample(float x, float y, float[] out4)
        {
            float gx = (x - OriginXM) / TexelM - 0.5f, gy = (y - OriginYM) / TexelM - 0.5f;
            int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
            float fx = FieldQuery.WaveletNoiseTile.Quantise(gx - i0, WeightBits, WeightRound);
            float fy = FieldQuery.WaveletNoiseTile.Quantise(gy - j0, WeightBits, WeightRound);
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
            float cuMin, scMin;
            CellBound(x, y, out cuMin, out cuMax, out scMin, out scMax, out edgeM);
        }

        // FS11 (d) THE EMPTY CELL'S EXIT along the ray: the along-ray distance before the ray can leave the bilinear cell (texel-centre grid)
        // around (x, y), for the ray's horizontal chart velocity (ux, uy) per metre along the ray known within eps per axis (the place frame's
        // direction against the local one, the chart's scale): per axis the side ahead at (hi - x) / (u + eps), the side behind at (x - lo) /
        // (eps - u) where eps > u (the ray may drift back); the smallest. GPU twin CloudFieldDome.cginc FieldMapCellExit.
        internal float CellExit(float x, float y, float ux, float uy, float eps)
        {
            float gx = (x - OriginXM) / TexelM - 0.5f, gy = (y - OriginYM) / TexelM - 0.5f;
            float fx = gx - (float)Math.Floor(gx), fy = gy - (float)Math.Floor(gy);
            return Math.Min(AxisExit(fx * TexelM, (1f - fx) * TexelM, ux, eps), AxisExit(fy * TexelM, (1f - fy) * TexelM, uy, eps));
        }

        // The bilinear cell's index (its lower-left texel) around (x, y).
        internal void CellIndex(float x, float y, out int i0, out int j0)
        {
            i0 = (int)Math.Floor((x - OriginXM) / TexelM - 0.5f);
            j0 = (int)Math.Floor((y - OriginYM) / TexelM - 0.5f);
        }

        private static float AxisExit(float behind, float ahead, float u, float eps)
        {
            float r = float.PositiveInfinity;
            if (u + eps > 0f) r = Math.Min(r, ahead / (u + eps));
            if (eps - u > 0f) r = Math.Min(r, behind / (eps - u));
            return r;
        }

        // The same with the smallest cover of each type over the four texels (a lower bound of the bilinear cover in the cell).
        internal void CellBound(float x, float y, out float cuMin, out float cuMax, out float scMin, out float scMax, out float edgeM)
        {
            float gx = (x - OriginXM) / TexelM - 0.5f, gy = (y - OriginYM) / TexelM - 0.5f;
            int i0 = (int)Math.Floor(gx), j0 = (int)Math.Floor(gy);
            cuMax = 0f;
            scMax = 0f;
            cuMin = 1f;
            scMin = 1f;
            for (int dj = 0; dj < 2; dj++)
            for (int di = 0; di < 2; di++)
            {
                int i = Math.Max(0, Math.Min(Nx - 1, i0 + di)), j = Math.Max(0, Math.Min(Ny - 1, j0 + dj));
                int k = (j * Nx + i) * 4;
                cuMax = Math.Max(cuMax, Rgba[k] / 255f);
                scMax = Math.Max(scMax, Rgba[k + 1] / 255f);
                cuMin = Math.Min(cuMin, Rgba[k] / 255f);
                scMin = Math.Min(scMin, Rgba[k + 1] / 255f);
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
