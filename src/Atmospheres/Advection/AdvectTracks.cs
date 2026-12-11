using System;
using System.Collections.Generic;

namespace ReDefinition.Atmospheres.Advection
{
    // A LISTED WEATHER ENTITY (P2-v4 cell and system list: deep-convective cells and system centres). It STEERS the weather state in its
    // area (cover, type, top, rain, anvil band) and is NEVER drawn as a cloud object (D-FIELD-1; INTEGRATION C5 amendment). Advect() needs
    // only its id, birth, life, birth anchor and, for rotating systems, the angular rate and radius of its rigid frame.
    internal struct WeatherEntity
    {
        // the counter-based id of the entity (P2's catalogue)
        internal long Id;
        internal double BirthUt;
        internal double LifeSeconds;
        // the position at birth (unit vector, body-fixed frame)
        internal Vec3d BirthAnchor;
        // a rotating system's angular rate (rad/s, right-handed about the outward axis) and radius (m); 0 for cells
        internal double AngularRate;
        internal double RadiusM;
    }

    // The track answer (P10-v4 5 "object (track) mode Advect(cell or system id, UT) -> position, velocity, frame (rotation angle)").
    internal struct TrackState
    {
        internal Vec3d Position;
        // the steering wind at the position (m/s, east and north)
        internal double EastMs, NorthMs;
        // the rigid frame's turn since birth (rad): AngularRate x (UT - birth)
        internal double FrameAngle;
    }

    // OBJECT (TRACK) MODE (P10-v4 2.5; S0-PLAN P16 "object mode (h = 300 s, memoised)"; INTEGRATION C5 amendment):
    // X(UT) = X_birth + integral from t_birth to UT of u_steer, fixed RK2 steps h = 300 s aligned to t_birth (step n starts at
    // t_birth + n h, computed directly, never accumulated), the last partial step of length (UT - t_birth) - n h from the step grid to UT. One anchor at birth, no phases,
    // no phase blend: a weather cell's area is never steered twice at a phase switch, and system centres follow the tracks that shape the
    // wind (C5 amendment). u_steer is the SKELETON steering wind (P18); in S0 the stub band wind (UniformBandWind).
    // THE SUBSTEP RULE (P16-CHECK F4): each fixed 300 s step (aligned to birth) is integrated in n = ceil(300 s / StepLimit) equal RK2
    // substeps, so the general rule h <= min(300 s, 0.1 / |grad u|) of the one displacement definition holds in track mode too; for the
    // skeleton steering wind (0.1 / 4e-5 = 2 500 s) n is 1, i.e. exactly the plan's fixed 300 s steps.
    // THE MEMO: per track the states on its step grid (t_birth + n h), appended in order. A state is a pure function of (track, n): the
    // memo holds the same bits a cold computation gives, so a lattice UT answered from a warm memo (<= one partial step) equals the cold
    // answer bitwise (A1). The memo key is the full track definition (P16-CHECK F2): Id, birth UT, life and the birth anchor (their bits),
    // so an Id reused with another birth or anchor never gets another track's states. Memory: <= LifeSeconds / 300 + 1 states per track
    // (P10-v4 RAM row: <= 1 024 x 504 x 24 B = 12 MB worst).
    internal sealed class AdvectTracks
    {
        internal const double StepSeconds = AdvectGroups.TrackStepSeconds;
        // the rigid frame's fade before a system's death, as a share of the field phase length T_eff (Claude, P16-CHECK F1; the plan names no
        // window): the weight falls by smoothstep from 1 to 0 over the last FrameFadeShare x T_eff before birth + life, and is 0 at death
        internal const double FrameFadeShare = 0.5;

        private struct TrackKey : IEquatable<TrackKey>
        {
            private readonly long id, birth, life, ax, ay, az;

            internal TrackKey(WeatherEntity e)
            {
                id = e.Id;
                birth = BitConverter.DoubleToInt64Bits(e.BirthUt);
                life = BitConverter.DoubleToInt64Bits(e.LifeSeconds);
                ax = BitConverter.DoubleToInt64Bits(e.BirthAnchor.X);
                ay = BitConverter.DoubleToInt64Bits(e.BirthAnchor.Y);
                az = BitConverter.DoubleToInt64Bits(e.BirthAnchor.Z);
            }

            public bool Equals(TrackKey o)
            {
                return id == o.id && birth == o.birth && life == o.life && ax == o.ax && ay == o.ay && az == o.az;
            }

            public override bool Equals(object obj)
            {
                return obj is TrackKey && Equals((TrackKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    long h = id * 31 + birth;
                    h = h * 31 + life;
                    h = h * 31 + ax;
                    h = h * 31 + ay;
                    h = h * 31 + az;
                    return (int)(h ^ (h >> 32));
                }
            }
        }

        private readonly ISteeringWind wind;
        private readonly double radius;
        private readonly int substeps;
        private readonly Dictionary<TrackKey, List<Vec3d>> memo = new Dictionary<TrackKey, List<Vec3d>>();
        private readonly object gate = new object();

        // RK2 steps taken (full and partial; the cost counter of the T1a timing row)
        internal long StepsTaken { get; private set; }

        internal AdvectTracks(ISteeringWind steeringWind, double radiusM)
        {
            if (steeringWind == null) throw new ArgumentNullException("steeringWind");
            if (!(radiusM > 0.0)) throw new ArgumentOutOfRangeException("radiusM");
            wind = steeringWind;
            radius = radiusM;
            substeps = Math.Max(1, Trajectory.Substeps(StepSeconds, Trajectory.StepLimit(steeringWind)));
        }

        // RK2 substeps per fixed 300 s step
        internal int SubstepsPerStep { get { return substeps; } }

        internal int MemoEntities { get { lock (gate) return memo.Count; } }

        // the memo's states over all tracks (24 B each: three doubles), for the RAM row (P10-v4; P18 fix C2) and the largest per track
        internal long MemoStates
        {
            get
            {
                lock (gate)
                {
                    long n = 0;
                    foreach (List<Vec3d> l in memo.Values) n += l.Count;
                    return n;
                }
            }
        }

        internal int MemoLongestTrack
        {
            get
            {
                lock (gate)
                {
                    int n = 0;
                    foreach (List<Vec3d> l in memo.Values) if (l.Count > n) n = l.Count;
                    return n;
                }
            }
        }

        // Drop a track's memo (a dead entity; memory only, never a value change).
        internal void Forget(WeatherEntity e)
        {
            lock (gate) memo.Remove(new TrackKey(e));
        }

        internal void Clear()
        {
            lock (gate) memo.Clear();
        }

        internal static bool Alive(WeatherEntity e, double ut)
        {
            return !double.IsNaN(ut) && ut >= e.BirthUt && ut <= e.BirthUt + e.LifeSeconds;
        }

        // The entity at ut; false outside [birth, birth + life] or for a non-finite UT.
        internal bool TryTrack(WeatherEntity e, double ut, out TrackState s)
        {
            s = new TrackState();
            if (!Alive(e, ut) || double.IsInfinity(ut)) return false;
            double since = ut - e.BirthUt;
            long n = (long)Math.Floor(since / StepSeconds);
            // the division can round across a step border: keep t_n <= ut < t_n + h
            while (n > 0 && n * StepSeconds > since) n--;
            while ((n + 1) * StepSeconds <= since) n++;
            Vec3d p = StateAt(e, n);
            // the partial step from the step grid to UT, its length formed from the age (UT - birth) in double
            double rest = since - n * StepSeconds;
            if (rest > 0.0)
            {
                int m = Math.Max(1, Trajectory.Substeps(rest, Trajectory.StepLimit(wind)));
                p = Trajectory.IntegrateAges(wind, radius, p, e.BirthUt, n * StepSeconds, since, m);
                lock (gate) StepsTaken += m;
            }
            double east, north;
            wind.Velocity(p, ut, out east, out north);
            s.Position = p;
            s.EastMs = east;
            s.NorthMs = north;
            s.FrameAngle = e.AngularRate * since;
            return true;
        }

        // the state on the step grid at t_birth + n h
        private Vec3d StateAt(WeatherEntity e, long n)
        {
            lock (gate)
            {
                List<Vec3d> states;
                var key = new TrackKey(e);
                if (!memo.TryGetValue(key, out states))
                {
                    states = new List<Vec3d> { e.BirthAnchor };
                    memo.Add(key, states);
                }
                while (states.Count <= n)
                {
                    int k = states.Count - 1;
                    states.Add(Trajectory.IntegrateAges(wind, radius, states[k], e.BirthUt, k * StepSeconds, (k + 1) * StepSeconds, substeps));
                    StepsTaken += substeps;
                }
                return states[(int)n];
            }
        }

        // The rigid frame of a rotating system over a field phase of length phaseLength (map mode, AdvectMap.Inverse): centre at t_p and
        // at ut, spin AngularRate x (ut - t_p). False if the system is not alive over [t_p, ut] (a system born inside the phase has no frame
        // in it: Claude, the plan does not say; its area keeps the Lagrangian map and the next phase brings the frame in through the
        // consumer's phase blend) or has no radius.
        // DEATH INSIDE A PHASE (P16-CHECK F1): the frame fades out before the system dies, FadeOut = smoothstep over the last
        // FrameFadeShare x T_eff of the life (capped at the life), 1 at birth + life; after death there is no frame. The inverse map
        // inside the radius therefore goes continuously from the rigid frame to the Lagrangian map; no jump at the death time.
        internal bool TryFrame(WeatherEntity e, double phaseStart, double phaseLength, double ut, out RigidFrame frame)
        {
            frame = new RigidFrame();
            if (!(e.RadiusM > 0.0)) return false;
            TrackState a, b;
            if (!TryTrack(e, phaseStart, out a) || !TryTrack(e, ut, out b)) return false;
            frame.CentreStart = a.Position;
            frame.CentreNow = b.Position;
            frame.SpinAngle = e.AngularRate * (ut - phaseStart);
            frame.RadiusM = e.RadiusM;
            frame.FadeOut = DeathFade(e, phaseLength, ut);
            return true;
        }

        // 0 until the fade window before death, smoothstep up to 1 at birth + life
        internal static double DeathFade(WeatherEntity e, double phaseLength, double ut)
        {
            double window = Math.Min(FrameFadeShare * phaseLength, e.LifeSeconds);
            if (!(window > 0.0)) return 0.0;
            double toDeath = e.LifeSeconds - (ut - e.BirthUt);
            double s = 1.0 - toDeath / window;
            if (s <= 0.0) return 0.0;
            if (s >= 1.0) return 1.0;
            return s * s * (3.0 - 2.0 * s);
        }
    }
}
