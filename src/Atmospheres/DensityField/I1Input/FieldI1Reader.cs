using System;
using System.Threading;
using System.Threading.Tasks;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.DensityField.Stub;
using ReDefinition.Atmospheres.DensityField.Terrain;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.WeatherState;

// Namespace DensityField.I1Input (not DensityField): FieldTables' key hashes the statics of every class in the field's own namespace and
// its Stub namespace; the reader changes the map's VALUES after the tables were built and keyed (the tables are calibrated in the type
// frame on forced covers, never on the map), so it stays out of the key, as the vertical map does (DensityField.Terrain).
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

        // raw: L0Cube.Count records at I1Layout.StrideBytes (the GPU keyframe's bytes); ut: the keyframe's lattice UT; reuse: a keyframe no
        // longer kept (FieldI1FeedCore.TakeSpare) whose arrays are overwritten (M1: no 12.6 MB of new arrays per keyframe), null = new arrays.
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

    // One 10-degree latitude band of the reader's rows (D-REAL-1 (1): "judged per 10-degree latitude band"): area-weighted means over the
    // map's sample texels in the band.
    internal struct FieldI1Band
    {
        internal int LatLoDeg;
        internal int Samples;
        // the band's area weight (sum of cos(lat) over its samples; the chart's texels are equal in latitude and longitude steps)
        internal double Weight;
        // I1's own total projected cover (all ten genera, I1's total_cover byte)
        internal double I1Total;
        // what the S0 field is asked to show: the shared column rule I1ColumnCover (OverlapRule.ColumnCover, D-P20-2 (2)) on what the field
        // draws, mapped as the map is (D-P20-4): Cu, and the deck amount (Sc + St + Ns) with its amount-weighted base and top in the deck
        // type's slot (Sc); every other amount 0
        internal double I1S0;
        // the map's per-type covers as written (the q_type inputs; MapSc is the deck type's, index 1)
        internal double MapCu, MapSc;
    }

    // THE FIELD-SIDE I1 READER (S0 P20, Done item "the stub I1 of P03 is replaced in the host by the generator's I1"; D-P20-3 item (1);
    // P20B-CHECK A4.5 / C5). Engine-free. It writes the S0 field's weather input from the generator's I1 bracket:
    //   WEATHER MAP (FieldWeatherMap, the field's chart about StubPlace): R = the Cu amount, G = the DECK amount of I1 (D-P20-4: the whole
    //     low-based stratiform layer Sc + St + Ns; projected cover per type). COVER ENTERS ONLY HERE (P3-v4 2.4 "ONE COVER MECHANISM: cover is set ONLY by the threshold t = q_type^-1(c_projected(x))
    //     from the weather map's cover"): the field's q_type tables turn the map's cover into its threshold; no other channel carries cover.
    //     B, A (the domain warp, a form channel) are kept from the map as built. The stub's painted cover, its mesoscale open cells and its
    //     closed-cell deck modulation do not enter (they set mean cover, which only I1 may).
    //   VERTICAL MAP (FieldVerticalMap, P17): delta_Cu = I1 Cu base - the Cu type's BaseM, delta_deck = the deck's amount-weighted I1 base -
    //     the deck type's (Sc's) BaseM (the per-type profile reads the base interpolated per sample, S0-PLAN P17); h_eff and Delta and the
    //     blend depth H_b from the terrain map (P11's raster, as built by the host).
    //   M1 (FIELD-I1-CHECK): with Buffers the build writes into reused arrays and a reused vertical map (no 40 MB of garbage per build).
    // THE O3 TIME BLEND (P2-v4 6 time contract, P10-v4 O3; P3-v4 5 "keyframes, interpolated advection-aware (O3)"):
    //   Value(x, t) = (1 - a) F_k(x - u_p (t - t_k)) + a F_{k+1}(x + u_p (t_{k+1} - t)),  a = (t - t_k) / (t_{k+1} - t_k),
    //   no extrapolation beyond t_{k+1} (a clamped to [0, 1]). u_p of each term is that keyframe's own pattern velocity read at x (the plan
    //   writes u_p without a keyframe index; reading each keyframe's own is the first-order form, named in FIELD-I1-REPORT). The offsets are
    //   moved on the sphere: north / R in latitude, east / (R cos lat) in longitude. Every field the map takes (amounts and bases) is
    //   blended by the same formula.
    // GRID READS: L0CubeSampler.Bilinear at the map texel's latitude / longitude (the chart's inverse of FieldVerticalMap.FromTerrain:
    //   lat = lat0 + y / R, lon = lon0 + x / (R cos lat0)).
    internal static class FieldI1Reader
    {
        internal const int BandDeg = 10;
        // [CLAUDE] the rows read every RowStride-th map texel in both axes (128^2 samples on the 1024^2 map): the rows are means, the
        // full-resolution map needs no column rule (the map carries per-type covers)
        internal const int RowStride = 8;

        internal sealed class Result
        {
            internal FieldVerticalMap Vertical;
            internal FieldI1Band[] Bands;
            internal double Alpha, KeyUtA, KeyUtB, WeatherUt;
            // map means (equal texel weights) of the written covers
            internal double MeanCu, MeanSc;
            // texels where a type's I1 base lies below the flat march shell's bottom (FieldHostFrame.RegionOf: min BaseM): the march would
            // cut that cloud's underside there (a row, never clamped)
            internal int BaseBelowShellTexels;
            internal double Seconds;
            // GF1 (CODE-CHECK fix 5): a build on P11's rasters: the lowest h_eff of its texels (the region's ground) and the h_eff at the
            // rect's centre (its blend depth); NaN without rasters
            internal double HEffMinM = double.NaN, HEffCentreM = double.NaN;
        }

        // M1 (FIELD-I1-CHECK, deviation 10): what a build may reuse instead of allocating. Values: the vertical map's value scratch (one map's
        // worth, kept here between builds); Into: a vertical map of the map's grid that the build rewrites in place (FieldVerticalMap.Rewrite)
        // and returns as Result.Vertical; null = a new one. The caller guarantees that nothing reads Into while the build runs (FieldI1Feed:
        // never the map the field holds).
        internal sealed class Buffers
        {
            internal float[] Values;
            internal FieldVerticalMap Into;
        }

        // map: written in place (R, G; B, A kept). terrain: the map's vertical frame (h_eff, Delta, H_b); null = flat ground at groundM with
        // the stub's blend depth. types: the field's two S0 types (Cu index 0, the deck type index 1). a / b: the bracket (b.Ut > a.Ut).
        // maxThreads: 0 = the runtime's default; else at most that many pool threads at below-normal priority (the game host's worker).
        // buffers: null = new arrays and a new vertical map (the tests); the game's feed passes its own.
        internal static Result Build(FieldWeatherMap map, FieldVerticalMap terrain, FieldType[] types, float groundM, double lat0Deg, double lon0Deg,
            double radiusM, FieldI1Keyframe a, FieldI1Keyframe b, double weatherUt, float lvM, int maxThreads = 0, Buffers buffers = null)
        {
            return Build(map, terrain, null, types, groundM, new CloudRender.PlaceFrame(lat0Deg, lon0Deg, radiusM), a, b, weatherUt, lvM, maxThreads, buffers);
        }

        // GF1 THE GROUND PER BUILD (D-GF-1; DESIGN 4 GF1 "per-build terrain from L0 raster"): P11's rasters on the L0 cube, h_real (the sea
        // surface 0 on an ocean body's sea texels, FieldVerticalMap.FromTerrain's rule) and h_eff; a build that moves the map's rect samples
        // them at its own texels (h_eff, Delta = h_real - h_eff) instead of copying the bind's terrain map.
        // GF1 CODE-CHECK fix 5: the build's blend depth H_b is the stub's rule (P2-v4 4.T: BL depth above the local effective ground + 1 km
        // Earth-eq / s_v) on the h_eff of the rasters at the rect's centre (not the stub's), with the body's s_v.
        internal sealed class Ground
        {
            internal readonly float[] RealGround, HEff;
            internal readonly double Sv;

            internal Ground(float[] heights, float[] hEff, bool ocean, double sv = double.NaN)
            {
                if (heights == null || hEff == null) throw new ArgumentNullException(heights == null ? "heights" : "hEff");
                Sv = double.IsNaN(sv) ? BodyWeather.DefaultSv : sv;
                HEff = hEff;
                RealGround = heights;
                if (!ocean) return;
                RealGround = new float[heights.Length];
                for (int i = 0; i < heights.Length; i++) RealGround[i] = Math.Max(heights[i], 0f);
            }
        }

        // GF1: the build in any chart (place: the chart's frame, geographic or anchor; PlaceFrame.LatLon is the chart's inverse). ground: the
        // rasters sampled per texel (null: the terrain map's values, which must then lie on the map's rect, or flat ground without one).
        internal static Result Build(FieldWeatherMap map, FieldVerticalMap terrain, Ground ground, FieldType[] types, float groundM, CloudRender.PlaceFrame place,
            FieldI1Keyframe a, FieldI1Keyframe b, double weatherUt, float lvM, int maxThreads = 0, Buffers buffers = null)
        {
            if (map == null) throw new ArgumentNullException("map");
            if (place == null) throw new ArgumentNullException("place");
            if (ground == null && terrain != null && !terrain.SameGrid(map))
                throw new ArgumentException("the terrain map lies on another rect than the weather map and no rasters are given", "terrain");
            double radiusM = place.RadiusM;
            if (types == null || types.Length < 2) throw new ArgumentException("the S0 field has two types (Cu, Sc)", "types");
            if (a == null || b == null) throw new ArgumentNullException(a == null ? "a" : "b");
            if (!(b.Ut > a.Ut)) throw new ArgumentException("the bracket's second keyframe must follow the first");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            double dk = b.Ut - a.Ut;
            double alpha = Math.Max(0.0, Math.Min(1.0, (weatherUt - a.Ut) / dk));
            // (t - t_k) and (t_{k+1} - t) in double (P2-v4 6: "reduced in double on the CPU"), within the bracket
            double dtA = alpha * dk, dtB = (1.0 - alpha) * dk;
            int nx = map.Nx, ny = map.Ny;
            float hb = terrain != null ? terrain.BlendDepthM : FieldVerticalMap.StubBlendDepthM(types, groundM, BodyWeather.DefaultSv);
            double heCentre = double.NaN;
            if (ground != null)
            {
                double clat, clon;
                place.LatLon(map.OriginXM + 0.5 * nx * map.TexelM, map.OriginYM + 0.5 * ny * map.TexelM, out clat, out clon);
                heCentre = L0CubeSampler.Bilinear(ground.HEff, clat, clon);
                hb = FieldVerticalMap.StubBlendDepthM(types, (float)heCentre, ground.Sv);
            }
            double heMin = double.PositiveInfinity;
            float[] vals = buffers != null && buffers.Values != null && buffers.Values.Length == nx * ny * FieldVerticalMap.Channels
                ? buffers.Values : FieldVerticalMap.NewValues(map);
            if (buffers != null) buffers.Values = vals;
            float baseCu = types[0].BaseM, baseSc = types[1].BaseM, shellBottom = Math.Min(baseCu, baseSc);
            byte[] rgba = map.Rgba;
            int below = 0;
            double sumCu = 0.0, sumSc = 0.0;
            object gate = new object();
            Action<int> row = j =>
            {
                double y = map.OriginYM + (j + 0.5) * map.TexelM;
                int belowRow = 0;
                double rowCu = 0.0, rowSc = 0.0, rowHeMin = double.PositiveInfinity;
                var s = new float[4];
                for (int i = 0; i < nx; i++)
                {
                    double x = map.OriginXM + (i + 0.5) * map.TexelM;
                    double lat, lon;
                    place.LatLon(x, y, out lat, out lon);
                    Blend(a, b, alpha, dtA, dtB, lat, lon, radiusM, s);
                    float cu = Clamp01(s[0]), sc = Clamp01(s[1]);
                    int k = (j * nx + i) * 4;
                    rgba[k] = I1Layout.UNorm8(cu);
                    rgba[k + 1] = I1Layout.UNorm8(sc);
                    rowCu += rgba[k] / 255.0;
                    rowSc += rgba[k + 1] / 255.0;
                    int v = (j * nx + i) * FieldVerticalMap.Channels;
                    vals[v] = s[2] - baseCu;
                    vals[v + 1] = s[3] - baseSc;
                    if (ground != null)
                    {
                        double he = L0CubeSampler.Bilinear(ground.HEff, lat, lon), hr = L0CubeSampler.Bilinear(ground.RealGround, lat, lon);
                        vals[v + FieldVerticalMap.ChH] = (float)he;
                        vals[v + FieldVerticalMap.ChD] = (float)(hr - he);
                        rowHeMin = Math.Min(rowHeMin, he);
                    }
                    else
                    {
                        vals[v + FieldVerticalMap.ChH] = terrain != null ? terrain.Value(i, j, FieldVerticalMap.ChH) : groundM;
                        vals[v + FieldVerticalMap.ChD] = terrain != null ? terrain.Value(i, j, FieldVerticalMap.ChD) : 0f;
                    }
                    if ((rgba[k] > 0 && s[2] < shellBottom) || (rgba[k + 1] > 0 && s[3] < shellBottom)) belowRow++;
                }
                lock (gate)
                {
                    below += belowRow;
                    sumCu += rowCu;
                    sumSc += rowSc;
                    heMin = Math.Min(heMin, rowHeMin);
                }
            };
            ForRows(ny, maxThreads, row);
            string note = "generator I1 (bases of Cu and the deck Sc + St + Ns, O3 blend a " + alpha.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) + ")"
                          + (ground != null ? " on P11's rasters sampled per texel" : terrain != null ? " on " + terrain.Note : " on flat ground");
            FieldVerticalMap vm = buffers != null ? buffers.Into : null;
            // S0 P20 R3: the light volume's frame weighted by this build's covers (the map's R, G written above); a reused map is pointed at
            // them before its rewrite, which recomputes the frame's spreads. GF1: a reused map of the same size takes the map's rect first.
            if (vm != null && vm.SameSize(map))
            {
                vm.MoveTo(map);
                vm.RebindCovers(map);
                vm.Rewrite(vals, hb, note);
            }
            else vm = new FieldVerticalMap(nx, ny, map.TexelM, map.OriginXM, map.OriginYM, vals, hb, note).FrameWith(map);
            vm.PrepareLift(types);
            var r = new Result
            {
                Vertical = vm, Alpha = alpha, KeyUtA = a.Ut, KeyUtB = b.Ut, WeatherUt = weatherUt, MeanCu = sumCu / (nx * (double)ny),
                MeanSc = sumSc / (nx * (double)ny), BaseBelowShellTexels = below,
                HEffMinM = ground != null ? heMin : double.NaN, HEffCentreM = heCentre,
            };
            r.Bands = Bands(map, a, b, alpha, dtA, dtB, place, lvM);
            r.Seconds = watch.Elapsed.TotalSeconds;
            return r;
        }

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

        // The blended I1 total cover and the S0 column cover at (lat, lon) (the rows), with the map's mapping (D-P20-4: the deck amount and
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

        // The 10-degree band rows over every RowStride-th map texel, weighted by cos(lat).
        internal static FieldI1Band[] Bands(FieldWeatherMap map, FieldI1Keyframe a, FieldI1Keyframe b, double alpha, double dtA, double dtB,
            double lat0Deg, double lon0Deg, double radiusM, float lvM)
        {
            return Bands(map, a, b, alpha, dtA, dtB, new CloudRender.PlaceFrame(lat0Deg, lon0Deg, radiusM), lvM);
        }

        // GF1: in any chart. The band weight: equal chart steps are equal arcs along the chart's meridians (y) and cos(y / R) arcs along its
        // parallels (x); the geographic chart's cos(lat0) is the same for every texel, so cos(lat) x that weight is the area weight there
        // (the rows as before); an anchor chart's area weight is cos(y / R).
        internal static FieldI1Band[] Bands(FieldWeatherMap map, FieldI1Keyframe a, FieldI1Keyframe b, double alpha, double dtA, double dtB,
            CloudRender.PlaceFrame place, float lvM)
        {
            var bands = new FieldI1Band[180 / BandDeg];
            for (int k = 0; k < bands.Length; k++) bands[k].LatLoDeg = -90 + k * BandDeg;
            double radiusM = place.RadiusM;
            var amount = new float[I1Layout.Genera];
            var baseM = new float[I1Layout.Genera];
            var topM = new float[I1Layout.Genera];
            for (int j = RowStride / 2; j < map.Ny; j += RowStride)
            {
                double y = map.OriginYM + (j + 0.5) * map.TexelM;
                for (int i = RowStride / 2; i < map.Nx; i += RowStride)
                {
                    double x = map.OriginXM + (i + 0.5) * map.TexelM;
                    double lat, lon;
                    place.LatLon(x, y, out lat, out lon);
                    if (lat < -90.0 || lat >= 90.0) continue;
                    int band = Math.Min(bands.Length - 1, (int)Math.Floor((lat + 90.0) / BandDeg));
                    double w = place.Geographic ? Math.Cos(lat * Math.PI / 180.0) : Math.Cos(y / radiusM);
                    double total, s0, cu, sc;
                    BlendRows(a, b, alpha, dtA, dtB, lat, lon, radiusM, lvM, amount, baseM, topM, out total, out s0, out cu, out sc);
                    int k = (j * map.Nx + i) * 4;
                    bands[band].Samples++;
                    bands[band].Weight += w;
                    bands[band].I1Total += w * total;
                    bands[band].I1S0 += w * s0;
                    bands[band].MapCu += w * map.Rgba[k] / 255.0;
                    bands[band].MapSc += w * map.Rgba[k + 1] / 255.0;
                }
            }
            for (int k = 0; k < bands.Length; k++)
            {
                if (!(bands[k].Weight > 0.0)) continue;
                double wt = bands[k].Weight;
                bands[k].I1Total /= wt;
                bands[k].I1S0 /= wt;
                bands[k].MapCu /= wt;
                bands[k].MapSc /= wt;
            }
            return bands;
        }

        // One row line per band with samples ("lat -10..0: n 1234, I1 total 0.412, I1 S0 (Cu + deck Sc+St+Ns, I1ColumnCover) 0.233, map Cu
        // 0.05 deck 0.19").
        internal static string[] BandLines(FieldI1Band[] bands)
        {
            var lines = new System.Collections.Generic.List<string>();
            foreach (FieldI1Band b in bands)
            {
                if (b.Samples == 0) continue;
                lines.Add("lat " + b.LatLoDeg + ".." + (b.LatLoDeg + BandDeg) + ": n " + b.Samples + ", I1 total " + F(b.I1Total) + ", I1 S0 (Cu + deck Sc+St+Ns, I1ColumnCover) "
                          + F(b.I1S0) + ", map Cu " + F(b.MapCu) + " deck " + F(b.MapSc));
            }
            return lines.ToArray();
        }

        // THE STUB'S COVER BACK (the fallback, FIELD-I1-REPORT: no keyframe ready): the painted bytes of the map as built (R, G; B, A are
        // the same bytes in both).
        internal static void RestoreStub(FieldWeatherMap map, byte[] stubRgba)
        {
            if (stubRgba == null || stubRgba.Length != map.Rgba.Length) throw new ArgumentException("the stub map's bytes", "stubRgba");
            Buffer.BlockCopy(stubRgba, 0, map.Rgba, 0, stubRgba.Length);
        }

        private static void ForRows(int ny, int maxThreads, Action<int> row)
        {
            if (maxThreads <= 0)
            {
                Parallel.For(0, ny, row);
                return;
            }
            var options = new ParallelOptions { MaxDegreeOfParallelism = maxThreads };
            Parallel.For(0, ny, options,
                () =>
                {
                    ThreadPriority before = Thread.CurrentThread.Priority;
                    Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                    return before;
                },
                (j, state, before) =>
                {
                    row(j);
                    return before;
                },
                before => Thread.CurrentThread.Priority = before);
        }

        private static double Wrap(double lonDeg)
        {
            return (lonDeg + 540.0) % 360.0 - 180.0;
        }

        private static float Clamp01(float v)
        {
            return v < 0f ? 0f : (v > 1f ? 1f : v);
        }

        private static string F(double v)
        {
            return v.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
