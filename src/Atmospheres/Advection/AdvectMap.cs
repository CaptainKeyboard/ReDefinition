using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres.Advection
{
    // A SYSTEM'S RIGID FRAME over one phase (P10-v4 2.5 map mode: "Inside a system's radius (P2 systems with rotation: cyclones, TCs) the map
    // is replaced, with a smooth weight over the radius, by the system's RIGID frame (translation of its centre + rotation at its angular
    // rate)"). The centre positions come from Advect()'s object (track) mode (G-OBJ), so the fine pattern and the system's track agree.
    internal struct RigidFrame
    {
        // the system centre at the phase start t_p and at the lookup UT (unit vectors)
        internal Vec3d CentreStart;
        internal Vec3d CentreNow;
        // the frame's turn since t_p (rad, right-handed about the outward centre axis: counter-clockwise seen from above)
        internal double SpinAngle;
        // the system radius (m): weight 1 inside RigidInnerShare x radius, falling smoothly to 0 at the radius
        internal double RadiusM;
        // the fade before the system's death (0 = full weight, 1 = none; AdvectTracks.DeathFade): the weight is multiplied by 1 - FadeOut
        internal double FadeOut;
    }

    // What one inverse lookup did (A14 "map inverse converges (residual < 1 m) at every pixel").
    // CALLERS MUST READ Converged (P16-CHECK F8): when Newton does not reach NewtonToleranceM within its iterations (a singular Jacobian or a
    // non-invertible map, i.e. crossing trajectories), Inverse returns its LAST ITERATE with Converged false and ResidualM the distance (m)
    // by which that iterate's forward map misses x. There is no silent fallback; the consumer decides (A14 requires convergence everywhere,
    // so a false here is a defect to report, not a value to use).
    internal struct InverseStats
    {
        internal int Iterations;
        internal double ResidualM;
        internal bool Converged;
        // the summed rigid-frame weight at the point (0 outside every system)
        internal double RigidWeight;
    }

    // MAP MODE OF ONE GROUP AND PHASE (P10-v4 2.5 "Map mode (G-CU, G-BAND)"; S0-PLAN P16 "map mode (Lagrangian)"):
    // forward trajectories of the coarse lattice (cubed sphere, 6 faces of Cells^2 cells, default 64: ~15 km spacing on Kerbin) from t_p,
    // stored at J = 8 snapshot times s_j = t_p + j T_eff / 7 inside the phase, each snapshot a pure function of (t_p, j) (the RK2 steps
    // through the earlier segments are the same operations in every order). Per lookup the node position at UT is Hermite-interpolated
    // between snapshots (velocities from u_g at the snapshot positions).
    // Lattice (Claude): equiangular cubed sphere; nodes on the cell corners, (Cells + 1)^2 per face (the face edges are shared in position,
    // so each face interpolates on its own without a neighbour lookup): 6 x 65^2 = 25 350 nodes against the plan's 6 x 64^2 = 24 576 points.
    // Interpolation in space (Claude): each corner node's motion over the phase is a ROTATION of the sphere (axis-angle vector from its start
    // to its position at UT); the four rotation vectors are blended bilinearly in the face angles and applied to the point. At t_p every
    // rotation is 0 and the map is the identity; at a node the map is the node's trajectory; between nodes the error is the bilinear
    // interpolation error of the smooth rotation-vector field (second order in the ~15 km cell; measured in P16AdvectTests).
    // Pixel lookup: x0 = inverse map of x by Newton iterations (P10-v4 "2-3 Newton iterations on the coarse map"; invertible while
    // trajectories do not cross), in the tangent plane, Jacobian by a 1 m finite difference, from the first-order guess x - u(x) (UT - t_p).
    // D-FIELD-1: the map moves the noise coordinates of the ONE field; it carries no cloud and no cloud list. Cover is read at the current
    // position by the consumer (P10-v4 2.5 recheck N5), never through this map.
    // CPU path in double (the reference). Nodes are evaluated lazily and memoised (a memo of a pure function: the same bits whenever they are
    // computed), so a CPU lookup costs only the nodes it touches; the GPU build of all nodes is the warp tier's (P21).
    internal sealed class AdvectMap
    {
        internal const int DefaultCells = 64;
        internal const int Snapshots = 8;
        internal const int NewtonMaxIterations = 8;
        internal const double NewtonToleranceM = 1e-3;
        internal const double JacobianStepM = 1.0;
        internal const double RigidInnerShare = 0.5;

        // face normal, u and v axes (equiangular gnomonic faces)
        private static readonly Vec3d[] FaceN =
        {
            new Vec3d(1, 0, 0), new Vec3d(-1, 0, 0), new Vec3d(0, 1, 0), new Vec3d(0, -1, 0), new Vec3d(0, 0, 1), new Vec3d(0, 0, -1),
        };
        private static readonly Vec3d[] FaceU =
        {
            new Vec3d(0, 1, 0), new Vec3d(0, -1, 0), new Vec3d(-1, 0, 0), new Vec3d(1, 0, 0), new Vec3d(0, 1, 0), new Vec3d(0, 1, 0),
        };
        private static readonly Vec3d[] FaceV =
        {
            new Vec3d(0, 0, 1), new Vec3d(0, 0, 1), new Vec3d(0, 0, 1), new Vec3d(0, 0, 1), new Vec3d(-1, 0, 0), new Vec3d(1, 0, 0),
        };

        private sealed class NodeTrack
        {
            internal readonly Vec3d[] P = new Vec3d[Snapshots];
            internal readonly Vec3d[] V = new Vec3d[Snapshots];
            internal int Count;
        }

        private readonly ISteeringWind wind;
        private readonly double radius;
        private readonly int cells;
        private readonly int segmentSteps;
        private readonly Dictionary<int, NodeTrack> nodes = new Dictionary<int, NodeTrack>();
        private readonly object gate = new object();

        internal AdvectPhase Phase { get; private set; }
        internal int Cells { get { return cells; } }
        internal double RadiusM { get { return radius; } }
        // nodes evaluated so far (memo size)
        internal int NodesEvaluated { get { lock (gate) return nodes.Count; } }

        internal AdvectMap(ISteeringWind wind, double radiusM, AdvectPhase phase, int cells = DefaultCells)
        {
            if (wind == null) throw new ArgumentNullException("wind");
            if (!(radiusM > 0.0)) throw new ArgumentOutOfRangeException("radiusM");
            if (cells < 1) throw new ArgumentOutOfRangeException("cells");
            if (AdvectGroups.Mode(phase.Group) != AdvectMode.Map) throw new ArgumentException("group " + phase.Group + " is not a map group", "phase");
            this.wind = wind;
            radius = radiusM;
            this.cells = cells;
            Phase = phase;
            segmentSteps = Math.Max(1, Trajectory.Substeps(SegmentSeconds, Trajectory.StepLimit(wind)));
        }

        internal double SegmentSeconds { get { return Phase.Length / (Snapshots - 1); } }

        // the age of snapshot j, s_j - t_p (s); every time inside the phase is formed as t_p + age (Trajectory.IntegrateAges)
        internal double SnapshotAge(int j)
        {
            return Phase.Length * j / (Snapshots - 1);
        }

        // s_j
        internal double SnapshotTime(int j)
        {
            return Phase.Start + SnapshotAge(j);
        }

        // ---------------------------------------------------------------- lattice geometry

        internal static Vec3d FacePoint(int f, double a, double b)
        {
            return (FaceN[f] + FaceU[f] * Math.Tan(a) + FaceV[f] * Math.Tan(b)).Normalized();
        }

        internal static void Locate(Vec3d p, out int f, out double a, out double b)
        {
            f = 0;
            double best = double.NegativeInfinity;
            for (int k = 0; k < 6; k++)
            {
                double d = Vec3d.Dot(p, FaceN[k]);
                if (d > best)
                {
                    best = d;
                    f = k;
                }
            }
            a = Math.Atan2(Vec3d.Dot(p, FaceU[f]), best);
            b = Math.Atan2(Vec3d.Dot(p, FaceV[f]), best);
        }

        internal double NodeAngle(int i)
        {
            return -0.25 * Math.PI + i * (0.5 * Math.PI) / cells;
        }

        internal Vec3d NodeStart(int f, int i, int j)
        {
            return FacePoint(f, NodeAngle(i), NodeAngle(j));
        }

        private int NodeKey(int f, int i, int j)
        {
            return (f * (cells + 1) + i) * (cells + 1) + j;
        }

        // ---------------------------------------------------------------- node trajectories (lazy, memoised)

        // The node's position at snapshot j (pure in (t_p, j)).
        internal Vec3d NodeSnapshot(int f, int i, int j, int snap)
        {
            NodeTrack n = Track(f, i, j, snap);
            return n.P[snap];
        }

        private NodeTrack Track(int f, int i, int j, int upTo)
        {
            lock (gate)
            {
                int key = NodeKey(f, i, j);
                NodeTrack n;
                if (!nodes.TryGetValue(key, out n))
                {
                    n = new NodeTrack();
                    Vec3d p0 = NodeStart(f, i, j);
                    n.P[0] = p0;
                    n.V[0] = Trajectory.Wind(wind, p0, SnapshotTime(0));
                    n.Count = 1;
                    nodes.Add(key, n);
                }
                while (n.Count <= upTo)
                {
                    int s = n.Count;
                    Vec3d p = Trajectory.IntegrateAges(wind, radius, n.P[s - 1], Phase.Start, SnapshotAge(s - 1), SnapshotAge(s), segmentSteps);
                    n.P[s] = p;
                    n.V[s] = Trajectory.Wind(wind, p, SnapshotTime(s));
                    n.Count = s + 1;
                }
                return n;
            }
        }

        // The node's position at ut (Hermite between the bracketing snapshots).
        internal Vec3d NodeAt(int f, int i, int j, double ut)
        {
            double age = ut - Phase.Start;
            int s = (int)Math.Floor(age / SegmentSeconds);
            if (s < 0) s = 0;
            if (s > Snapshots - 2) s = Snapshots - 2;
            NodeTrack n = Track(f, i, j, s + 1);
            double a0 = SnapshotAge(s), a1 = SnapshotAge(s + 1);
            double d = a1 - a0;
            double u = (age - a0) / d;
            double u2 = u * u, u3 = u2 * u;
            double h00 = 2.0 * u3 - 3.0 * u2 + 1.0, h10 = u3 - 2.0 * u2 + u, h01 = -2.0 * u3 + 3.0 * u2, h11 = u3 - u2;
            double k = d / radius;
            return (n.P[s] * h00 + n.V[s] * (h10 * k) + n.P[s + 1] * h01 + n.V[s + 1] * (h11 * k)).Normalized();
        }

        private void CheckUt(double ut)
        {
            if (double.IsNaN(ut) || ut < Phase.Start || ut > Phase.Start + Phase.Length)
                throw new ArgumentOutOfRangeException("ut", "UT " + ut.ToString("R") + " outside the phase [" + Phase.Start.ToString("R") + ", " + (Phase.Start + Phase.Length).ToString("R") + "]");
        }

        // the rotation vector (axis x angle) carrying the node's start to its position at ut
        private Vec3d NodeRotation(int f, int i, int j, double ut)
        {
            Vec3d a = NodeStart(f, i, j);
            Vec3d b = NodeAt(f, i, j, ut);
            Vec3d k = Vec3d.Cross(a, b);
            double s = k.Length;
            if (s == 0.0) return new Vec3d(0.0, 0.0, 0.0);
            return k * (Math.Atan2(s, Vec3d.Dot(a, b)) / s);
        }

        private static Vec3d ApplyRotation(Vec3d p, Vec3d rot)
        {
            double a = rot.Length;
            if (a == 0.0) return p;
            return Sphere.Rotate(p, rot * (1.0 / a), a).Normalized();
        }

        // ---------------------------------------------------------------- forward and inverse

        // X(ut) of the material point that was at x0 at t_p (the Lagrangian map, without rigid frames).
        internal Vec3d Forward(Vec3d x0, double ut)
        {
            CheckUt(ut);
            return ForwardUnchecked(x0, ut);
        }

        private Vec3d ForwardUnchecked(Vec3d x0, double ut)
        {
            int f;
            double a, b;
            Locate(x0, out f, out a, out b);
            double scale = cells / (0.5 * Math.PI);
            double xa = (a + 0.25 * Math.PI) * scale, xb = (b + 0.25 * Math.PI) * scale;
            int i = (int)Math.Floor(xa), j = (int)Math.Floor(xb);
            if (i < 0) i = 0;
            if (i > cells - 1) i = cells - 1;
            if (j < 0) j = 0;
            if (j > cells - 1) j = cells - 1;
            double fa = xa - i, fb = xb - j;
            Vec3d r00 = NodeRotation(f, i, j, ut), r10 = NodeRotation(f, i + 1, j, ut);
            Vec3d r01 = NodeRotation(f, i, j + 1, ut), r11 = NodeRotation(f, i + 1, j + 1, ut);
            Vec3d rot = r00 * ((1.0 - fa) * (1.0 - fb)) + r10 * (fa * (1.0 - fb)) + r01 * ((1.0 - fa) * fb) + r11 * (fa * fb);
            return ApplyRotation(x0, rot);
        }

        // x0 = the inverse map of x at ut: the phase-frame position whose material point is at x now. Rigid frames (may be null) replace the
        // Lagrangian inverse inside their radius with a smooth weight.
        // maxIterations: the Newton cap (default NewtonMaxIterations); see InverseStats for the non-converged answer.
        internal Vec3d Inverse(Vec3d x, double ut, IList<RigidFrame> frames, out InverseStats stats, int maxIterations = NewtonMaxIterations)
        {
            CheckUt(ut);
            stats = new InverseStats();
            Vec3d g = Sphere.Move(x, -Trajectory.Wind(wind, x, ut), ut - Phase.Start, radius);
            Vec3d r = Sphere.Log(x, ForwardUnchecked(g, ut), radius);
            double res = r.Length;
            int it = 0;
            while (res > NewtonToleranceM && it < maxIterations)
            {
                it++;
                Vec3d ge = Sphere.East(g), gn = Sphere.North(g);
                Vec3d xe = Sphere.East(x), xn = Sphere.North(x);
                Vec3d fe = Sphere.Log(x, ForwardUnchecked(Sphere.Move(g, ge, JacobianStepM, radius), ut), radius) - r;
                Vec3d fn = Sphere.Log(x, ForwardUnchecked(Sphere.Move(g, gn, JacobianStepM, radius), ut), radius) - r;
                double j11 = Vec3d.Dot(fe, xe) / JacobianStepM, j12 = Vec3d.Dot(fn, xe) / JacobianStepM;
                double j21 = Vec3d.Dot(fe, xn) / JacobianStepM, j22 = Vec3d.Dot(fn, xn) / JacobianStepM;
                double re = Vec3d.Dot(r, xe), rn = Vec3d.Dot(r, xn);
                double det = j11 * j22 - j12 * j21;
                if (!(Math.Abs(det) > 1e-12)) break;
                double de = -(j22 * re - j12 * rn) / det, dn = -(-j21 * re + j11 * rn) / det;
                g = Sphere.Move(g, ge * de + gn * dn, 1.0, radius);
                r = Sphere.Log(x, ForwardUnchecked(g, ut), radius);
                res = r.Length;
            }
            stats.Iterations = it;
            stats.ResidualM = res;
            stats.Converged = res <= NewtonToleranceM;
            if (frames == null || frames.Count == 0) return g;

            Vec3d sum = new Vec3d(0.0, 0.0, 0.0);
            double wsum = 0.0;
            for (int k = 0; k < frames.Count; k++)
            {
                RigidFrame fr = frames[k];
                double w = RigidWeight(fr, x, radius);
                if (w <= 0.0) continue;
                sum = sum + RigidInverse(fr, x) * w;
                wsum += w;
            }
            stats.RigidWeight = wsum;
            if (wsum <= 0.0) return g;
            if (wsum >= 1.0) return (sum * (1.0 / wsum)).Normalized();
            return (g * (1.0 - wsum) + sum).Normalized();
        }

        // The rigid frame's inverse: undo the centre's translation, then the spin about the start centre.
        internal static Vec3d RigidInverse(RigidFrame fr, Vec3d x)
        {
            Vec3d y = Sphere.Carry(fr.CentreNow, fr.CentreStart, x);
            return Sphere.Rotate(y, fr.CentreStart, -fr.SpinAngle).Normalized();
        }

        // 1 inside RigidInnerShare x radius, smoothstep down to 0 at the radius (Claude: the plan asks a smooth weight over the radius),
        // times 1 - FadeOut (the fade before the system's death)
        internal static double RigidWeight(RigidFrame fr, Vec3d x, double bodyRadiusM)
        {
            if (!(fr.RadiusM > 0.0) || fr.FadeOut >= 1.0) return 0.0;
            double keep = 1.0 - Math.Max(0.0, fr.FadeOut);
            double d = Sphere.Distance(x, fr.CentreNow, bodyRadiusM);
            double r0 = RigidInnerShare * fr.RadiusM;
            if (d <= r0) return keep;
            if (d >= fr.RadiusM) return 0.0;
            double s = (d - r0) / (fr.RadiusM - r0);
            return keep * (1.0 - s * s * (3.0 - 2.0 * s));
        }

        // The displacement D = X(ut) - x0 at the current position x, east and north (m) in x's tangent frame. stats.Converged false: D is
        // from Newton's last iterate (see InverseStats).
        internal void Displacement(Vec3d x, double ut, IList<RigidFrame> frames, out double eastM, out double northM, out InverseStats stats)
        {
            Vec3d x0 = Inverse(x, ut, frames, out stats);
            Vec3d d = -Sphere.Log(x, x0, radius);
            Sphere.ToEastNorth(x, d, out eastM, out northM);
        }
    }
}
