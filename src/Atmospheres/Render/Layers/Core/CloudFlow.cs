using System;

namespace ReDefinition.Atmospheres
{
    // N3 (WOLKEN-KONZEPT, the forms' orientation from the local flow): where a cloud class with a stretch above 1 is stretched and along which axis, per place.
    //
    // The flow texture (Size: the weather maps' grid, RGBA; xy the low band, zw the high band) holds per band the axis as a doubled angle times a strength 0 to 1:
    // (cos 2a, sin 2a) x s, so an axis (a and a + pi are the same street) interpolates between texels. The strength and the axis are the sum of two parts:
    //   the wind:        streets and streaks lie along the band's wind; their strength rises with its speed (StreetFromMs to StreetFullMs);
    //   the deformation: a front's cloud bands lie along the flow's dilatation axis; their strength rises with the total deformation (BandFromPerS to BandFullPerS).
    // A class's effective stretch is 1 + (its stretch - 1) x the strength: round in calm air.
    //
    // A place's axis cannot turn the field's coordinates about the map's origin (thousands of km away a slowly turning axis shears the field). The field is read
    // about ANCHORS instead: cells of half the class's field tile, each stretching the place about its own centre and reading the field at a hashed offset of its own,
    // so neighbouring cells are independent; across a border (BorderShare of a cell on each side) the Gaussian values of the two (at a corner four) cells are blended
    // and divided by sqrt(sum of the weights squared), which keeps the field's distribution and so the cover's share. The cell hash repeats every PeriodCells cells,
    // so a layer's drift is wrapped to that period (a whole number of tiles) without a jump. The shader's FieldReadAnchored (CloudCells.cginc) is this code's twin.
    internal static class CloudFlow
    {
        internal const int Width = 512, Height = 256;
        // TUNING (no source; toward the reference pictures): the band wind at which streets and streaks begin and are full, the deformation (1/s) at which the frontal bands
        // begin and are full (Kerbin's lows turn at 1e-4 to 1.4e-3 1/s, PRUEFPROTOKOLL 453).
        internal const double StreetFromMs = 4.0, StreetFullMs = 12.0;
        internal const double BandFromPerS = 1.5e-4, BandFullPerS = 6e-4;
        // The cell as a share of the class's field tile, the border's half width as a share of a cell, the hash's period in cells.
        internal const double CellShare = 0.5;
        // The border's half width (the tuning key cloud.flowBorder, 0.02 to 0.5; the shader's _CloudFlowP.y; CloudFieldGpu.Apply sets both): a narrower border reads fewer cells.
        internal const double DefaultBorderShare = 0.15;
        private static double borderShare = DefaultBorderShare;

        internal static double BorderShare
        {
            get { return borderShare; }
            set { borderShare = Math.Min(0.5, Math.Max(0.02, value)); }
        }
        internal const int PeriodCells = 64;

        // The last map round's flow for the CPU twins (the shadow's field; CloudFieldGpu.SetFlow sets it with the texture), null until a round had the flow maps.
        private static volatile float[] current;

        internal static float[] Current
        {
            get { return current; }
            set { current = value; }
        }

        // The flow texture's data (Width x Height x 4, row 0 at the north) from the flow maps (WeatherMapKind FlowLowEast to DeformationAxisHigh); into may be reused.
        internal static float[] Build(float[] lowE, float[] lowN, float[] highE, float[] highN, float[] defLow, float[] axisLow, float[] defHigh, float[] axisHigh, float[] into = null)
        {
            int n = Width * Height;
            if (into == null || into.Length != n * 4) into = new float[n * 4];
            for (int k = 0; k < n; k++)
            {
                double x, y;
                Band(lowE[k], lowN[k], defLow[k], axisLow[k], out x, out y);
                into[k * 4] = (float)x;
                into[k * 4 + 1] = (float)y;
                Band(highE[k], highN[k], defHigh[k], axisHigh[k], out x, out y);
                into[k * 4 + 2] = (float)x;
                into[k * 4 + 3] = (float)y;
            }
            return into;
        }

        // One band's doubled-angle vector: the wind's part and the deformation's part, its length at most 1.
        internal static void Band(double east, double north, double deformation, double axis, out double x, out double y)
        {
            double speed = Math.Sqrt(east * east + north * north);
            double sw = SmoothStep(StreetFromMs, StreetFullMs, speed);
            double sd = SmoothStep(BandFromPerS, BandFullPerS, deformation);
            x = 0.0;
            y = 0.0;
            if (sw > 0.0)
            {
                // cos 2a, sin 2a of the wind's direction a from its components
                x += sw * (east * east - north * north) / (speed * speed);
                y += sw * 2.0 * east * north / (speed * speed);
            }
            if (sd > 0.0)
            {
                x += sd * Math.Cos(2.0 * axis);
                y += sd * Math.Sin(2.0 * axis);
            }
            double len = Math.Sqrt(x * x + y * y);
            if (len > 1.0)
            {
                x /= len;
                y /= len;
            }
        }

        // The axis (cos, sin) and the effective stretch of a class's stretch from a band's doubled-angle vector.
        internal static void Axis(double x, double y, double stretch, out double axCos, out double axSin, out double effective)
        {
            double len = Math.Sqrt(x * x + y * y), s = Math.Min(1.0, len);
            // calm air: no axis (the shader's FieldAxis: atan2(0, 0) is undefined on the GPU)
            double a = len > 1e-4 ? 0.5 * Math.Atan2(y, x) : 0.0;
            axCos = Math.Cos(a);
            axSin = Math.Sin(a);
            effective = 1.0 + (stretch - 1.0) * s;
        }

        // A band's doubled-angle vector at a map coordinate (u any value, wrapped; v 0 north to 1 south), bilinear as the texture's filter reads it.
        internal static void Sample(float[] data, double u, double v, int band, out double x, out double y)
        {
            double fx = (u - Math.Floor(u)) * Width - 0.5, fy = Math.Min(Math.Max(v, 0.0), 1.0) * Height - 0.5;
            int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
            double tx = fx - x0, ty = fy - y0;
            x = 0.0;
            y = 0.0;
            for (int dy = 0; dy < 2; dy++)
            {
                int row = Math.Max(0, Math.Min(Height - 1, y0 + dy));
                double wy = dy == 0 ? 1.0 - ty : ty;
                for (int dx = 0; dx < 2; dx++)
                {
                    int col = ((x0 + dx) % Width + Width) % Width;
                    double w = wy * (dx == 0 ? 1.0 - tx : tx);
                    int k = (row * Width + col) * 4 + band * 2;
                    x += w * data[k];
                    y += w * data[k + 1];
                }
            }
        }

        // The size of a class's anchor cell in m and the drift's period (PeriodCells cells: a whole number of the class's tiles).
        internal static double CellM(double scale)
        {
            return CellShare * CloudField.TileM / scale;
        }

        internal static double WrapDrift(double driftM, double scale)
        {
            double p = PeriodCells * CellM(scale);
            return driftM - Math.Floor(driftM / p) * p;
        }

        // The hashed offset of an anchor cell, as shares of a tile (the shader's FieldAnchorOffset: the same integer hash).
        internal static void AnchorOffset(long cx, long cy, out double ox, out double oy)
        {
            uint ix = (uint)(cx & (PeriodCells - 1)), iy = (uint)(cy & (PeriodCells - 1));
            uint h = unchecked(ix * 0x8DA6B343u ^ iy * 0xD8163841u ^ 0x51EDu);
            h ^= h >> 15;
            h = unchecked(h * 0x2C1B3C6Du);
            h ^= h >> 12;
            h = unchecked(h * 0x297A2D39u);
            h ^= h >> 15;
            ox = (h & 0xFFFFu) / 65536.0;
            oy = (h >> 16) / 65536.0;
        }

        // The anchored read (the shader's FieldReadAnchored): G, the size of its gradient (per km; the cells' gradients taken as independent: sqrt(sum w^2 |grad|^2) / norm) and the coarse G at a place (m, the drift already off) of a class with
        // the axis and the effective stretch given, blended over the anchor cells around it.
        internal static void AnchoredChannels(CloudField.Living field, double xM, double yM, double scale, double axCos, double axSin, double stretch,
                                              out double g, out double grad, out double coarse)
        {
            double cell = CellM(scale), tile = CloudField.TileM / scale;
            double qx = xM / cell - 0.5, qy = yM / cell - 0.5;
            double ix = Math.Floor(qx), iy = Math.Floor(qy);
            double w1x = SmoothStep(0.5 - BorderShare, 0.5 + BorderShare, qx - ix), w1y = SmoothStep(0.5 - BorderShare, 0.5 + BorderShare, qy - iy);
            double sg = 0.0, sgrad = 0.0, sc = 0.0, sw2 = 0.0;
            for (int k = 0; k < 4; k++)
            {
                int ox = k & 1, oy = k >> 1;
                double w = (ox == 1 ? w1x : 1.0 - w1x) * (oy == 1 ? w1y : 1.0 - w1y);
                if (w <= 0.0) continue;
                long cx = (long)ix + ox, cy = (long)iy + oy;
                double ccx = (cx + 0.5) * cell, ccy = (cy + 0.5) * cell;
                double rx = xM - ccx, ry = yM - ccy;
                double along = (rx * axCos + ry * axSin) / stretch, across = -rx * axSin + ry * axCos;
                double hx, hy;
                AnchorOffset(cx, cy, out hx, out hy);
                double px = ccx + along * axCos - across * axSin + hx * tile, py = ccy + along * axSin + across * axCos + hy * tile;
                double gi, gxi, gyi, cci;
                CloudField.LifeChannels(field, px, py, scale, out gi, out gxi, out gyi, out cci);
                sg += w * gi;
                sc += w * cci;
                sgrad += w * w * (gxi * gxi + gyi * gyi);
                sw2 += w * w;
            }
            double inv = 1.0 / Math.Sqrt(Math.Max(sw2, 1e-12));
            g = sg * inv;
            coarse = sc * inv;
            grad = Math.Sqrt(sgrad) * inv;
        }

        // ---- N2 (WOLKEN-KONZEPT, the clouds carried by the local flow) ----
        //
        // The field is read at the place minus the band's wind at the place times a phase's age, plus the phase's offset: p - v_b(p) tau_i + O_i, for two phases half a
        // period apart. A phase lives (0.5 + FadeShare) of the period: it fades in over FadeShare, is alone for 0.5 - FadeShare, fades out over FadeShare while the other
        // fades in. Each new cycle reads an independent part of the field (its offset). In a fade each pixel reads ONE phase (TakesPhase0: its pick against the weight), the
        // history blends them: a dissolve that keeps the cover's share. (Two reads blended as sum(w G) / sqrt(sum w^2) cost the dense sky 1.1 ms even where unused,
        // PRUEFPROTOKOLL 455.) A place's age is at most (0.5 + FadeShare) x PeriodS: the flow's deformation (1e-5 to 1e-4 1/s) stretches a cloud by under half over it.
        // Without the wind texture: the layer's drift (the wind at the camera) as before.
        // TUNING (toward real clouds: cumulus live 15 to 60 min, sheets hours; F4's life runs on top of this): the period and the fade's share of it.
        internal const double PeriodS = 7200.0, FadeShare = 0.125;

        // The two phases' numbers at the life clock t (s): age (s), weight 0 to 1, offset in anchor cells (east, north).
        internal struct Phases
        {
            public double Tau0, W0, Ox0, Oy0, Tau1, W1, Ox1, Oy1;
        }

        // The test of the cost's worst case (cloud.flowCarryFade; CloudFieldGpu.Apply sets it): both phases at an even blend always.
        internal static bool ForceFade { get; set; }

        internal static Phases PhasesAt(double t)
        {
            var p = new Phases();
            Phase(t, 0, out p.Tau0, out p.W0, out p.Ox0, out p.Oy0);
            Phase(t, 1, out p.Tau1, out p.W1, out p.Ox1, out p.Oy1);
            if (ForceFade) p.W0 = p.W1 = 0.5;
            return p;
        }

        // One phase: its cycle n starts at (n - i / 2) x PeriodS; the cycles of both phases in order are k = 2 n + i, and neighbours (the two phases alive together)
        // differ by 1, so their offsets differ: (37 k mod 64, 23 k mod 64) whole cells (37 and 23 odd: consecutive k never share a value) plus a fraction (golden steps),
        // which also moves the plain read (its tile is two cells).
        internal static void Phase(double t, int i, out double tau, out double w, out double ox, out double oy)
        {
            double c = t / PeriodS + 0.5 * i;
            double n = Math.Floor(c), a = c - n;
            tau = a * PeriodS;
            double fadeIn = SmoothStep(0.0, FadeShare, a), fadeOut = SmoothStep(0.5, 0.5 + FadeShare, a);
            w = a < 0.5 ? fadeIn : 1.0 - fadeOut;
            long k = 2L * (long)n + i;
            long km = ((k % PeriodCells) + PeriodCells) % PeriodCells;
            ox = (37L * km) % PeriodCells + Frac(0.6180339887 * km);
            oy = (23L * km) % PeriodCells + Frac(0.7548776662 * km);
        }

        private static double Frac(double x)
        {
            return x - Math.Floor(x);
        }

        // The band winds' texture data (Width x Height x 4, row 0 at the north: low band east, north, high band east, north, m/s) from N1's maps; into may be reused.
        internal static float[] BuildWind(float[] lowE, float[] lowN, float[] highE, float[] highN, float[] into = null)
        {
            int n = Width * Height;
            if (into == null || into.Length != n * 4) into = new float[n * 4];
            for (int k = 0; k < n; k++)
            {
                into[k * 4] = lowE[k];
                into[k * 4 + 1] = lowN[k];
                into[k * 4 + 2] = highE[k];
                into[k * 4 + 3] = highN[k];
            }
            return into;
        }

        // The last map round's band winds for the CPU twins (CloudFieldGpu.SetFlow sets it with the texture), null until a round had them.
        private static volatile float[] currentWind;

        internal static float[] CurrentWind
        {
            get { return currentWind; }
            set { currentWind = value; }
        }

        // The phase a pixel takes in a fade (the shader's FieldCarriedPlace): phase 0 where its pick (0 to 1) is below phase 0's weight. Over the pixels and frames the share
        // of phase 0 is its weight, and the history blends the two (a dissolve). A reader without a pixel (the CPU twins, the shadow pass) takes the pick 0.5.
        internal static bool TakesPhase0(Phases p, double pick)
        {
            return pick < p.W0;
        }

        // The carried read (the shader's FieldCarriedPlace and FieldCloud's read): G, its gradient's size and the coarse G of a class at a place (m, no drift) with its band's
        // wind (m/s) in the phase the pick takes. anchored: the class is read about its anchors along (axCos, axSin) with the stretch st; otherwise the global read (the
        // street direction windCos, windSin, the class's stretch).
        internal static void CarriedChannels(CloudField.Living field, double xM, double yM, float[] cls, double windE, double windN, Phases p, bool anchored,
                                             double axCos, double axSin, double st, double windCos, double windSin, out double g, out double grad, out double coarse,
                                             double pick = 0.5)
        {
            bool first = TakesPhase0(p, pick);
            double cell = CellM(cls[2]), tau = first ? p.Tau0 : p.Tau1;
            double px = xM - windE * tau + (first ? p.Ox0 : p.Ox1) * cell, py = yM - windN * tau + (first ? p.Oy0 : p.Oy1) * cell;
            if (anchored)
            {
                AnchoredChannels(field, px, py, cls[2], axCos, axSin, st, out g, out grad, out coarse);
                return;
            }
            double along = (px * windCos + py * windSin) / cls[3], across = -px * windSin + py * windCos;
            double gx, gy;
            CloudField.LifeChannels(field, along * windCos - across * windSin, along * windSin + across * windCos, cls[2], out g, out gx, out gy, out coarse);
            grad = Math.Sqrt(gx * gx + gy * gy);
        }

        private static double SmoothStep(double a, double b, double x)
        {
            double t = Math.Min(Math.Max((x - a) / (b - a), 0.0), 1.0);
            return t * t * (3.0 - 2.0 * t);
        }
    }
}
