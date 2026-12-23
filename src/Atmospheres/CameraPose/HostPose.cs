using System;
using ReDefinition.Atmospheres.CloudRender;

namespace ReDefinition.Atmospheres.CameraPose
{
    // THE BODY FRAME FROM THE GAME'S OWN GEOGRAPHY (P07 review B1). Unity's world is LEFT-handed: numerically transform.right =
    // Cross(up, forward), and with KSP's east-positive longitudes the longitude-90 point lies at -Cross(north, lon0). The body frame's
    // axes are therefore taken from the game's three surface points each (X = longitude 0, Y = longitude 90 E, Z = north, orthonormalised
    // by Gram-Schmidt), NOT Y = Cross(Z, X): the world -> body map then has determinant -1 in Unity's world and turns its left-handed
    // numbers into the right-handed body frame MarchCamera computes in (Right = Cross(Forward, up)). The camera's right, the geography,
    // the wind and the sun come out together. WorldHandedness records the world's numeric handedness (-1 in Unity, +1 in a right-handed
    // world); it is information, the camera check (HostFrame.RightAgreement) is the gate.
    internal sealed class BodyFrame
    {
        internal readonly Double3 Origin, X, Y, Z;
        // sign of Cross(Z, X) . Y in world numbers: -1 = a left-handed world (Unity, KSP), +1 = right-handed
        internal readonly double WorldHandedness;
        // the game's longitude-90 direction against the orthonormalised Y (1 = the three points are orthogonal as a sphere's are)
        internal readonly double Orthogonality;
        // S0 P09 (I11-S capture): the game's three surface points as given, so a capture rebuilds the frame bit for bit
        internal readonly Double3 Lat0Lon0, Lat0Lon90, NorthPole;

        private BodyFrame(Double3 origin, Double3 x, Double3 y, Double3 z, double handedness, double orthogonality, Double3 p0, Double3 p90, Double3 pn)
        {
            Origin = origin;
            X = x;
            Y = y;
            Z = z;
            WorldHandedness = handedness;
            Orthogonality = orthogonality;
            Lat0Lon0 = p0;
            Lat0Lon90 = p90;
            NorthPole = pn;
        }

        // From the body's world position and three world points the game names: latitude 0 / longitude 0, latitude 0 / longitude 90 and
        // the north pole (CelestialBody.GetWorldSurfacePosition at altitude 0).
        internal static BodyFrame FromSurfacePoints(Double3 bodyWorld, Double3 lat0Lon0, Double3 lat0Lon90, Double3 northPole)
        {
            Double3 z = (northPole - bodyWorld).Normalized;
            Double3 a = lat0Lon0 - bodyWorld;
            Double3 x = (a - z * Double3.Dot(a, z)).Normalized;
            Double3 b = lat0Lon90 - bodyWorld;
            Double3 y = (b - z * Double3.Dot(b, z) - x * Double3.Dot(b, x)).Normalized;
            double hand = Math.Sign(Double3.Dot(Double3.Cross(z, x), y));
            return new BodyFrame(bodyWorld, x, y, z, hand, Double3.Dot(b.Normalized, y), lat0Lon0, lat0Lon90, northPole);
        }

        // A world point in the body frame (double).
        internal Double3 Point(Double3 world)
        {
            Double3 r = world - Origin;
            return new Double3(Double3.Dot(r, X), Double3.Dot(r, Y), Double3.Dot(r, Z));
        }

        // A world direction in the body frame.
        internal Double3 Direction(Double3 world)
        {
            return new Double3(Double3.Dot(world, X), Double3.Dot(world, Y), Double3.Dot(world, Z));
        }
    }

    // The world pose of one frame as the game gives it (Unity world, double where the game has double).
    internal struct HostPose
    {
        internal Double3 CameraWorld, ForwardWorld, UpWorld, RightWorld;
        internal Double3 SunWorld;          // the lighting star's world position (GameGlobals.StarOf of the body)
        internal double SunRadiusM;         // GF2 fix: the star's radius (the game's CelestialBody.Radius; 0 = a point sun)
        internal BodyFrame Body;
        internal double FovYDeg;
        internal int Width, Height;         // the camera's internal pixels (the march's resolution)
        internal double DisplayHeight;      // the display's rows (theta_disp, D3-P05 THETA_DISP)
        internal double RenderUt;           // the game's UT (stand-in for P15's RenderUt)

        // The body-frame camera of a pose (double).
        internal static MarchCamera CameraOf(HostPose p)
        {
            Double3 pos = p.Body.Point(p.CameraWorld);
            Double3 fwd = p.Body.Direction(p.ForwardWorld), up = p.Body.Direction(p.UpWorld);
            return new MarchCamera(pos, fwd, up, p.FovYDeg, p.Width, p.Height);
        }
    }

    // The camera's depth decode from its PROJECTION (P07 review S1; memory 2026-11-27: KSP's flight camera renders with a float32 projection
    // whose far term stands for ~880 km, not the camera's 750 km far plane, so a decode with nearClipPlane / farClipPlane reads far depth
    // km too near). The composite decodes reversed Z as z = f n / (d (f - n) + n) = a / (d + b) with a = f n / (f - n), b = n / (f - n);
    // from the projection (OpenGL form, P22 = -(f + n) / (f - n), P23 = -2 f n / (f - n)): a = -P23 / 2, b = (-1 - P22) / 2 (as
    // SceneEyeDepth). The effective planes handed to the shader are n = a / (1 + b), f = a / b, so the unchanged shader decodes with the
    // GPU's own terms.
    internal static class DepthPlanes
    {
        // D-GF-71 (SAV1-METRIC-CHECK F7): a far / near ratio beyond float makes P22 exactly -1 (b = 0, far = inf, and the composite's
        // decode inf / inf = NaN lets no scene depth end a ray); b is held at MinB at least (far <= a / MinB, finite). KSP's flight camera
        // (b ~ 3e-7) is untouched
        internal const double MinB = 1e-8;

        internal static void FromProjection(float p22, float p23, out float near, out float far)
        {
            double a = -0.5 * p23, b = Math.Max(MinB, 0.5 * (-1.0 - p22));
            near = (float)(a / (1.0 + b));
            far = (float)(a / b);
        }
    }
}
