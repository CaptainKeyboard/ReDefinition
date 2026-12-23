using System;

// The namespace stays CloudRender, whose types' names are in the key of the dome field's stored tables (FieldTables.Key): another name would
// make every stored table a miss. It can be renamed when the dome field is gone (OLD-SYSTEMS row 1).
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
}
