using System;

namespace ReDefinition.Atmospheres.CloudRender
{
    // A double vector of the frame core (no Unity type: the core runs in the tests and in the host alike).
    internal struct Double3
    {
        internal readonly double X, Y, Z;

        internal Double3(double x, double y, double z)
        {
            X = x;
            Y = y;
            Z = z;
        }

        public static Double3 operator +(Double3 a, Double3 b) { return new Double3(a.X + b.X, a.Y + b.Y, a.Z + b.Z); }
        public static Double3 operator -(Double3 a, Double3 b) { return new Double3(a.X - b.X, a.Y - b.Y, a.Z - b.Z); }
        public static Double3 operator *(Double3 a, double s) { return new Double3(a.X * s, a.Y * s, a.Z * s); }
        public static Double3 operator *(double s, Double3 a) { return new Double3(a.X * s, a.Y * s, a.Z * s); }

        internal static double Dot(Double3 a, Double3 b) { return a.X * b.X + a.Y * b.Y + a.Z * b.Z; }

        internal static Double3 Cross(Double3 a, Double3 b)
        {
            return new Double3(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
        }

        internal double Length { get { return Math.Sqrt(Dot(this, this)); } }

        internal Double3 Normalized { get { return this * (1.0 / Length); } }

        public override string ToString() { return "(" + X.ToString("R") + ", " + Y.ToString("R") + ", " + Z.ToString("R") + ")"; }
    }

    // Two floats per component (hi + lo) of a double vector, split in double (P4-v4 "Shell intersection ... o as two-float hi + lo").
    internal struct TwoFloat3
    {
        internal readonly float Hx, Hy, Hz, Lx, Ly, Lz;

        internal TwoFloat3(Double3 v)
        {
            Hx = (float)v.X;
            Hy = (float)v.Y;
            Hz = (float)v.Z;
            Lx = (float)(v.X - Hx);
            Ly = (float)(v.Y - Hy);
            Lz = (float)(v.Z - Hz);
        }
    }

    // The camera in the BODY frame (origin body centre, body-fixed axes, metres), in double (P4-v4 R4, 3.3 P1, WP1). The player's body
    // frame: +Z the north pole, +X latitude 0 / longitude 0, +Y latitude 0 / longitude 90 E (P07 maps KSP's body transform onto it).
    internal sealed class MarchCamera
    {
        // ScaledSpace.ScaleFactor of the stock game (P4-v4 R4: "x ScaledSpace.ScaleFactor (6000)").
        internal const double ScaledSpaceFactor = 6000.0;

        internal readonly Double3 Position, Forward, Right, Up;
        internal readonly double TanX, TanY;
        internal readonly int Width, Height;

        internal MarchCamera(Double3 position, Double3 forward, Double3 upHint, double fovYDeg, int width, int height)
        {
            Position = position;
            Forward = forward.Normalized;
            Right = Double3.Cross(Forward, upHint).Normalized;
            Up = Double3.Cross(Right, Forward).Normalized;
            TanY = Math.Tan(0.5 * fovYDeg * Math.PI / 180.0);
            TanX = TanY * width / height;
            Width = width;
            Height = height;
        }

        private MarchCamera(Double3 position, MarchCamera axes)
        {
            Position = position;
            Forward = axes.Forward;
            Right = axes.Right;
            Up = axes.Up;
            TanX = axes.TanX;
            TanY = axes.TanY;
            Width = axes.Width;
            Height = axes.Height;
        }

        // The same axes at another position.
        internal MarchCamera At(Double3 position)
        {
            return new MarchCamera(position, this);
        }

        // Flight-type cameras: world positions of camera and body in double (a floating origin and Krakensbane move both; the difference
        // is what the march sees). The player's world axes are the body axes (P07 applies the body's rotation).
        internal static Double3 BodyFrameFromWorld(Double3 cameraWorld, Double3 bodyWorld)
        {
            return cameraWorld - bodyWorld;
        }

        // Map view / tracking station: the scaled-space camera's pose about the body's scaled position, times the scale factor, in double.
        internal static Double3 BodyFrameFromScaled(Double3 cameraScaled, Double3 bodyScaled)
        {
            return (cameraScaled - bodyScaled) * ScaledSpaceFactor;
        }

        // The unit ray of internal pixel (px, py) (centres at +0.5, y up), jitter in internal pixels, in double.
        internal Double3 Ray(double px, double py, double jitterX = 0.0, double jitterY = 0.0)
        {
            double sx = (px + jitterX) / Width * 2.0 - 1.0;
            double sy = (py + jitterY) / Height * 2.0 - 1.0;
            return (Forward + Right * (sx * TanX) + Up * (sy * TanY)).Normalized;
        }

        // Pixel coordinates (centres at +0.5) of a camera-relative point through this unjittered camera; false behind the camera.
        internal bool Project(Double3 relative, out double px, out double py)
        {
            double z = Double3.Dot(relative, Forward);
            px = (Double3.Dot(relative, Right) / (z * TanX) * 0.5 + 0.5) * Width;
            py = (Double3.Dot(relative, Up) / (z * TanY) * 0.5 + 0.5) * Height;
            return z > 0.0;
        }

        // The pixel angle by P4-v4 2's definition (DECISIONS D3-P05 THETA_DISP): vertical FOV / rows (rad); 60 deg: 1.09 mrad at 960
        // internal rows, 0.727 mrad at 1440 display rows.
        internal double ThetaInternal { get { return FovYRad / Height; } }

        internal double FovYRad { get { return 2.0 * Math.Atan(TanY); } }
    }

    // The chart's place frame in the body frame: P0 on the sphere of radius R, unit east, north, up. Two kinds:
    //   GEOGRAPHIC (P03 StubPlace; PlaceFrame(lat, lon, R)): Meridian = the equator point of the place's meridian, Pole = the body's north
    //     pole, the chart equirectangular about the place's latitude (x = R cos(lat0) dlon, y = R (lat - lat0)).
    //   ANCHOR (GLOBAL FEED GF1, D-GF-1; PlaceFrame(anchorUp, pole, R)): a rotated frame whose equator runs through the anchor A: Meridian
    //     = Up = A, Pole = P (unit(r x v) of the ground track at the anchor, D-GF-1 F1), East = P x A, LatitudeRad 0; the chart is the
    //     same formula with lat0 = 0 (x = R atan2(p.E, p.A), y = R atan2(p.P, sqrt(p.A^2 + p.E^2))), so the shader reads either kind
    //     unchanged (_MarchPlaceA / _MarchPlaceP, _MarchPlaceLat = (0, R, R)). A rotation of the frame about P by theta is an EXACT shift
    //     x' = x - R theta of every body point (the along-track move).
    internal sealed class PlaceFrame
    {
        internal readonly double RadiusM, LatitudeRad;
        internal readonly Double3 P0, East, North, Up;
        // The chart's axes: Meridian = the chart's lon-0 equator point, Pole = the chart's pole.
        internal readonly Double3 Meridian, Pole;
        // the geographic kind's place (degrees as given; NaN for an anchor frame)
        internal readonly double LatitudeDeg = double.NaN, LongitudeDeg = double.NaN;

        internal bool Geographic { get { return !double.IsNaN(LatitudeDeg); } }

        internal PlaceFrame(double latDeg, double lonDeg, double radiusM)
        {
            RadiusM = radiusM;
            LatitudeDeg = latDeg;
            LongitudeDeg = lonDeg;
            Up = Direction(latDeg, lonDeg);
            double lon = lonDeg * Math.PI / 180.0, lat = latDeg * Math.PI / 180.0;
            LatitudeRad = lat;
            East = new Double3(-Math.Sin(lon), Math.Cos(lon), 0.0);
            North = new Double3(-Math.Sin(lat) * Math.Cos(lon), -Math.Sin(lat) * Math.Sin(lon), Math.Cos(lat));
            Meridian = new Double3(Math.Cos(lon), Math.Sin(lon), 0.0);
            Pole = new Double3(0.0, 0.0, 1.0);
            P0 = Up * radiusM;
        }

        // GF1 THE ANCHOR FRAME: anchorUp the anchor's unit up, pole any vector with a component across it (made orthonormal to the up).
        internal PlaceFrame(Double3 anchorUp, Double3 pole, double radiusM)
        {
            RadiusM = radiusM;
            Double3 a = anchorUp.Normalized;
            Double3 p = (pole - a * Double3.Dot(pole, a)).Normalized;
            Up = a;
            Meridian = a;
            Pole = p;
            North = p;
            East = Double3.Cross(p, a).Normalized;
            LatitudeRad = 0.0;
            P0 = a * radiusM;
        }

        // GF1 THE CHART'S INVERSE: the unit direction of chart point (x, y). Geographic: lat = lat0 + y / R, lon = lon0 + x / (R cos lat0)
        // (the reader's formula, bit for bit); anchor: dir = cos(y/R) (cos(x/R) A + sin(x/R) E) + sin(y/R) P (DESIGN 2.2).
        internal Double3 Inverse(double x, double y)
        {
            if (Geographic)
            {
                double lat, lon;
                LatLon(x, y, out lat, out lon);
                return Direction(lat, lon);
            }
            double u = x / RadiusM, v = y / RadiusM, cv = Math.Cos(v);
            return Meridian * (cv * Math.Cos(u)) + East * (cv * Math.Sin(u)) + Pole * Math.Sin(v);
        }

        // The body latitude / longitude (deg, longitude in [-180, 180)) of chart point (x, y).
        internal void LatLon(double x, double y, out double latDeg, out double lonDeg)
        {
            if (Geographic)
            {
                latDeg = LatitudeDeg + y / RadiusM * 180.0 / Math.PI;
                lonDeg = LongitudeDeg + x / (RadiusM * Math.Cos(LatitudeDeg * Math.PI / 180.0)) * 180.0 / Math.PI;
                lonDeg = (lonDeg + 540.0) % 360.0 - 180.0;
                return;
            }
            LatLonOf(Inverse(x, y), out latDeg, out lonDeg);
        }

        // The latitude / longitude (deg) of a body-frame direction (+Z the north pole, +X lat 0 / lon 0).
        internal static void LatLonOf(Double3 d, out double latDeg, out double lonDeg)
        {
            double r = d.Length;
            latDeg = Math.Asin(Math.Max(-1.0, Math.Min(1.0, d.Z / r))) * 180.0 / Math.PI;
            lonDeg = Math.Atan2(d.Y, d.X) * 180.0 / Math.PI;
            if (lonDeg >= 180.0) lonDeg -= 360.0;
        }

        // The chart point of a body direction (or point; its length is ignored): Chart's x, y.
        internal void ChartOf(Double3 p, out double x, out double y)
        {
            double z;
            Chart(p.Normalized * RadiusM, out x, out y, out z);
        }

        // GF1: this anchor frame turned about its pole by theta (rad): the exact along-track move (every body point's x drops by R theta).
        internal PlaceFrame TurnedAboutPole(double theta)
        {
            Double3 a = Meridian * Math.Cos(theta) + East * Math.Sin(theta);
            return new PlaceFrame(a, Pole, RadiusM);
        }

        // GF1: this anchor frame turned about its east axis by beta (rad): the anchor moves by R beta along the chart's y (the cross-track
        // re-anchor; the chart of a body point then moves by R beta in y up to a residual of ~ d (1 / cos(beta) - 1) at distance d, R1).
        internal PlaceFrame TurnedAboutEast(double beta)
        {
            Double3 a = Meridian * Math.Cos(beta) + Pole * Math.Sin(beta);
            Double3 p = Pole * Math.Cos(beta) - Meridian * Math.Sin(beta);
            return new PlaceFrame(a, p, RadiusM);
        }

        internal static Double3 Direction(double latDeg, double lonDeg)
        {
            double lat = latDeg * Math.PI / 180.0, lon = lonDeg * Math.PI / 180.0;
            return new Double3(Math.Cos(lat) * Math.Cos(lon), Math.Cos(lat) * Math.Sin(lon), Math.Sin(lat));
        }

        // The body-frame point at latitude / longitude and altitude.
        internal Double3 Point(double latDeg, double lonDeg, double altitudeM)
        {
            return Direction(latDeg, lonDeg) * (RadiusM + altitudeM);
        }

        // The march's chart in double (reference of CloudMarch.cginc's MarchStubChart) = P03's StubPlace.ToLocal (equirectangular about
        // the place): x = R cos(lat0) dlon, dlon = atan2(p.East, p.Meridian); y = R (lat - lat0), lat = atan2(p.Pole, sqrt(p.Meridian^2 +
        // p.East^2)); z = |p| - R.
        internal void Chart(Double3 p, out double x, out double y, out double z)
        {
            double e = Double3.Dot(p, East), a = Double3.Dot(p, Meridian), pz = Double3.Dot(p, Pole);
            x = RadiusM * Math.Cos(LatitudeRad) * Math.Atan2(e, a);
            y = RadiusM * (Math.Atan2(pz, Math.Sqrt(a * a + e * e)) - LatitudeRad);
            z = p.Length - RadiusM;
        }
    }

    // The settings of the march (P4-v4 values; "(own value)" where the plan names none).
    internal sealed class MarchSettings
    {
        internal float AlphaMax = 0.25f;     // P4-v4 step allocator (a)
        internal float CStep = 4f;           // P4-v4 (b)
        internal float KLod = 1f;            // P4-v4 2.0
        internal float MinStepM = 0.25f;     // P4-v4 floor / entry regime
        internal float TMin = 0.003f;        // P4-v4 R13 early termination
        internal float NMax = 128f;          // (own value) the only F4 tier knob (C13); P4-v4 names no Medium value
        internal float Requeries = 2f;       // (own value) re-queries of a step that overshoots alpha_max
        internal int VerticalCells = 4;      // P3-v4 ">= 4 vertical cells across the shell at orbit levels" -> h_cell
        internal float FootprintBlend;       // 0 = w_lvl (P4-v4 2.0 rules (1)-(3) set it in game)
        internal float Omega0 = 1f;          // liquid cloud material (CLOUD_SITES_LIQUID_OMEGA0)
        internal float FlatJ = 0.95f;        // (own value) FLAT LIGHT STAND-IN, gamma display units; P06 replaces it with CloudLight
        // FS2 (FS1-CHECK rank 2): the floor of a step after a CLEAR sample (m; 0 = none, P05) and the number of samples that integrate the
        // cap's remainder (1 = P05's single step).
        internal float ClearFloorM;
        internal float CapSamples = 1f;
    }

    // The occupied region of the stub (ColumnBounds stand-in): altitude range and a bounding sphere of the painted map region.
    internal sealed class OccupiedRegion
    {
        internal readonly double BottomM, TopM;
        internal readonly Double3 Centre;
        internal readonly double RadiusM;
        internal readonly double GroundM;   // ground under the region (h_eff; the stub lies over the sea: 0)

        internal OccupiedRegion(double bottomM, double topM, Double3 centre, double radiusM, double groundM = 0.0)
        {
            BottomM = bottomM;
            TopM = topM;
            Centre = centre;
            RadiusM = radiusM;
            GroundM = groundM;
        }
    }

    // The per-frame constants of CloudMarch.cginc as the GPU receives them (floats), built in double (P4-v4 WP1 frame core).
    internal sealed class MarchConstants
    {
        internal float[] CamHi = new float[4], CamLo = new float[4], CamFwd = new float[4], CamRight = new float[4], CamUp = new float[4];
        internal float[] Target = new float[4], ShellC = new float[4], ShellR = new float[4];
        internal float[] PlaceE = new float[4], PlaceN = new float[4], PlaceU = new float[4], PlaceA = new float[4], PlaceP = new float[4];
        internal float[] PlaceLat = new float[4], Bounds = new float[4];
        internal float[] Footprint = new float[4], Step = new float[4], Limits = new float[4], Light = new float[4], Overlap = new float[4];
        internal float[] Floor2 = new float[4];   // x clear-air floor (m), y cap-remainder samples (FS2)

        // The shell's altitude range this frame: the occupied range grown by half the footprint at the region's far side (the
        // footprint-filtered field's vertical box reaches w / 2 beyond a layer, so the march must cover it to keep column totals).
        internal double ShellBottomM, ShellTopM;

        internal static MarchConstants Build(MarchCamera cam, double displayHeight, PlaceFrame place, OccupiedRegion region, MarchSettings s,
            float lvM, int stbnSlice, double jitterX = 0.0, double jitterY = 0.0)
        {
            var k = new MarchConstants();
            Double3 o = cam.Position;
            var two = new TwoFloat3(o);
            Set(k.CamHi, two.Hx, two.Hy, two.Hz, 0f);
            Set(k.CamLo, two.Lx, two.Ly, two.Lz, 0f);
            Set(k.CamFwd, cam.Forward, 0.0);
            Set(k.CamRight, cam.Right, cam.TanX);
            Set(k.CamUp, cam.Up, cam.TanY);
            Set(k.Target, cam.Width, cam.Height, (float)jitterX, (float)jitterY);

            double thetaInt = cam.ThetaInternal;
            double thetaDisp = cam.FovYRad / displayHeight;
            double far = (region.Centre - o).Length + region.RadiusM;
            // D3-P05: the field's vertical filter is min(w_f, shell / 4) wide, so the shell grows by half of that at most; never below the
            // ground (the filter is clipped there).
            double hCellM = (region.TopM - region.BottomM) / s.VerticalCells;
            double halfW = 0.5 * Math.Min(s.KLod * thetaDisp * far, hCellM);
            k.ShellBottomM = Math.Max(region.BottomM - halfW, region.GroundM);
            k.ShellTopM = region.TopM + halfW;
            double R = place.RadiusM, rTop = R + k.ShellTopM, rBot = R + k.ShellBottomM;
            double oo = Double3.Dot(o, o);
            Set(k.ShellC, (float)(oo - rTop * rTop), (float)(oo - rBot * rBot), (float)(oo - R * R), 0f);
            Set(k.ShellR, (float)rTop, (float)rBot, (float)R, 0f);
            // Directions of the local frame (w unused) and the chart's axes with the camera's components (o . axis in double).
            Set(k.PlaceE, place.East, Double3.Dot(o, place.East));
            Set(k.PlaceN, place.North, 0.0);
            Set(k.PlaceU, place.Up, 0.0);
            Set(k.PlaceA, place.Meridian, Double3.Dot(o, place.Meridian));
            Set(k.PlaceP, place.Pole, Double3.Dot(o, place.Pole));
            Set(k.PlaceLat, (float)place.LatitudeRad, (float)(place.RadiusM * Math.Cos(place.LatitudeRad)), (float)place.RadiusM, 0f);
            Set(k.Bounds, region.Centre - o, region.RadiusM + halfW);
            Set(k.Footprint, (float)thetaDisp, (float)thetaInt, s.KLod, s.FootprintBlend);
            Set(k.Step, s.AlphaMax, s.CStep, (float)hCellM, s.MinStepM);
            Set(k.Limits, s.NMax, s.TMin, s.Requeries, stbnSlice);
            Set(k.Light, s.FlatJ, s.FlatJ, s.FlatJ, s.Omega0);
            Set(k.Overlap, lvM, 0f, 0f, 0f);
            Set(k.Floor2, s.ClearFloorM, s.CapSamples, 0f, 0f);
            return k;
        }

        // R3 / GF3 (global-feed DESIGN 2.4 "_MarchBounds = whole shell"): the bound sphere widened to the whole shell, the body's centre
        // (-o from the camera) with the shell top's radius: every ray is then clipped by the shell's spheres only (the region's sphere
        // about the chart no longer cuts the far cloud).
        // GF-PKG-4 item 1 (V8's far cover loss, third round): the radius is the LIFTED shell's top, the flat top + liftM (the largest lift of
        // the chart's tiles and of the far level, CloudDensityField.cginc FieldLiftMax): with the flat top's radius the bound cut every
        // segment FieldShellLift extends over lifted tiles at the flat top (lo = the flat top's entry), i.e. all cloud the vertical map
        // raises above the flat layer (terrain under it, raised bases) was never marched in any view with the shell-wide bound (the game
        // host adds its float margin, FieldHostFrame.WideBoundMarginM; no static here: this namespace's statics are in the tables' key)
        internal void WidenToShell(Double3 o, double liftM = 0.0)
        {
            Set(Bounds, new Double3(-o.X, -o.Y, -o.Z), ShellR[0] + Math.Max(liftM, 0.0));
        }

        private static void Set(float[] a, float x, float y, float z, float w)
        {
            a[0] = x;
            a[1] = y;
            a[2] = z;
            a[3] = w;
        }

        private static void Set(float[] a, Double3 v, double w)
        {
            Set(a, (float)v.X, (float)v.Y, (float)v.Z, (float)w);
        }

        // ---------------------------------------------------------------- float twins of the shader's geometry

        // MarchRay in float (unit ray of pixel centre (px, py) given as the pixel index + 0.5).
        internal void Ray(float px, float py, out float dx, out float dy, out float dz)
        {
            float sx = (px + Target[2]) / Target[0] * 2f - 1f, sy = (py + Target[3]) / Target[1] * 2f - 1f;
            dx = CamFwd[0] + sx * CamRight[3] * CamRight[0] + sy * CamUp[3] * CamUp[0];
            dy = CamFwd[1] + sx * CamRight[3] * CamRight[1] + sy * CamUp[3] * CamUp[1];
            dz = CamFwd[2] + sx * CamRight[3] * CamRight[2] + sy * CamUp[3] * CamUp[2];
            float inv = 1f / (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
            dx *= inv;
            dy *= inv;
            dz *= inv;
        }

        // MarchB, MarchDisc: the two-float perpendicular form; returns r - |o - b d| = disc / (r + |q|) (m).
        internal float SignedDistancePrecise(float dx, float dy, float dz, float r)
        {
            float b = (CamHi[0] * dx + CamHi[1] * dy + CamHi[2] * dz) + (CamLo[0] * dx + CamLo[1] * dy + CamLo[2] * dz);
            float qx = (CamHi[0] - b * dx) + CamLo[0], qy = (CamHi[1] - b * dy) + CamLo[1], qz = (CamHi[2] - b * dz) + CamLo[2];
            float qq = qx * qx + qy * qy + qz * qz;
            float disc = r * r - qq;
            return disc / (r + (float)Math.Sqrt(qq));
        }

        // MarchStubChart's x, y in float (the shader's operations, CloudSitesAtan2's twin) for the point o + t d.
        internal void StubChart(float t, float dx, float dy, float dz, out float x, out float y)
        {
            float e = PlaceE[3] + t * (dx * PlaceE[0] + dy * PlaceE[1] + dz * PlaceE[2]);
            float a = PlaceA[3] + t * (dx * PlaceA[0] + dy * PlaceA[1] + dz * PlaceA[2]);
            float pz = PlaceP[3] + t * (dx * PlaceP[0] + dy * PlaceP[1] + dz * PlaceP[2]);
            x = PlaceLat[1] * Sites.CumulusSiteKernel.Atan2(e, a);
            y = PlaceLat[2] * (Sites.CumulusSiteKernel.Atan2(pz, (float)Math.Sqrt(a * a + e * e)) - PlaceLat[0]);
        }

        // The naive one-float form: (b^2 - (|o|^2 - r^2)) / (2 r).
        internal float SignedDistanceNaive(float dx, float dy, float dz, float r)
        {
            float ox = CamHi[0] + CamLo[0], oy = CamHi[1] + CamLo[1], oz = CamHi[2] + CamLo[2];
            float b = ox * dx + oy * dy + oz * dz;
            float c = (ox * ox + oy * oy + oz * oz) - r * r;
            return (b * b - c) / (2f * r);
        }
    }

    // The exact limb of a sphere seen by a camera, in double (FT3 reference): for an image column, the continuous row where the pixel ray
    // grazes the sphere (r - |o - b d| = 0), by bisection over the row coordinate. NaN when the column has no crossing in [y0, y1].
    internal static class LimbReference
    {
        internal static double SignedDistance(MarchCamera cam, double px, double py, double r)
        {
            Double3 d = cam.Ray(px, py);
            double b = Double3.Dot(cam.Position, d);
            Double3 q = cam.Position - d * b;
            return r - q.Length;
        }

        internal static double CrossingRow(MarchCamera cam, double px, double y0, double y1, double r)
        {
            double f0 = SignedDistance(cam, px, y0, r), f1 = SignedDistance(cam, px, y1, r);
            if (double.IsNaN(f0) || double.IsNaN(f1) || Math.Sign(f0) == Math.Sign(f1)) return double.NaN;
            for (int i = 0; i < 80; i++)
            {
                double m = 0.5 * (y0 + y1), fm = SignedDistance(cam, px, m, r);
                if (Math.Sign(fm) == Math.Sign(f0))
                {
                    y0 = m;
                    f0 = fm;
                }
                else
                {
                    y1 = m;
                }
            }
            return 0.5 * (y0 + y1);
        }
    }
}
