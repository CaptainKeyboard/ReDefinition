using System;
using System.Collections.Generic;
using ReDefinition.Atmospheres.TimeBase;

namespace ReDefinition.Atmospheres.Advection
{
    // ADVECT(): THE ONE TIME-PURE ADVECTION FUNCTION (S0-PLAN P16; P10-v4 2.5 and 5 "Advect()"; DECISIONS D8; INTEGRATION C5 with its 12-04
    // amendment, C28). Owned by F12; used by F2 (cell and system positions), F3 (the field's convective height bands), F7/F6 (shafts by the
    // band's group), F8 (near precipitation). One instance per body.
    //   Phases(group, UT, class, rate)       the two phases of a field group: t_p, raw w_p (w_0 + w_1 = 1), T_eff (W stretch)
    //   Origin(phase, octave)                the phase origin O_p per octave: counter-based hash of (Seed, body, group, phase), in double
    //   Map(phase)                           map mode (G-CU): the Lagrangian displacement map of that phase, memoised (AdvectMap)
    //   CameraPoint(phase, camera, UT)       D at the camera's material point (G-F8's displacement; D_cam of a map group)
    //   Tracks                               object (track) mode (G-OBJ), memoised (AdvectTracks)
    // Everything is a pure function of (Seed, body, group, winds, inputs): no accumulated offset anywhere (D8), time in double, no state
    // that changes a value (the memos hold values of pure functions). Advect() returns RAW displacement and RAW phase weights; every blend is
    // the consumer's (C5). D-FIELD-1: the field groups move noise coordinates of the ONE field; G-OBJ moves weather entities that only steer
    // the weather state; nothing here is or places a cloud.
    // PRECISION (P10-v4 2.5): the CPU keeps D and O_p in double; a consumer forms its GPU noise coordinates from D_cam and O_p reduced per
    // octave in double (WrapCentred, or the field's per-read reduction FieldAdvectPhase), plus the small remainder D - D_cam near the camera.
    // No raw UT and no UT x wind ever reaches the GPU.
    internal sealed class Advect
    {
        // the span of a phase origin (m, Claude): O_p uniform in [-OriginSpanM / 2, OriginSpanM / 2) per axis, before the per-octave reduction
        internal const double OriginSpanM = 1048576.0;
        // maps kept per instance (two phases of G-CU, and the two of the next phase pair while a class changes)
        internal const int MapMemo = 4;

        private readonly ISteeringWind cuWind, f8Wind, objWind;
        private readonly int mapCells;
        private readonly LinkedList<AdvectMap> maps = new LinkedList<AdvectMap>();
        private readonly object gate = new object();

        internal ulong Seed { get; private set; }
        internal int Body { get; private set; }
        internal double RadiusM { get; private set; }
        internal AdvectTracks Tracks { get; private set; }

        // cuWind: G-CU's band steering wind (I1's band wind; in W the skeleton's); f8Wind: the wind at camera height (G-F8);
        // objWind: the skeleton steering wind for G-OBJ. In S0 all three are stub band winds (UniformBandWind) until P18 / P20.
        internal Advect(ulong seed, int body, double radiusM, ISteeringWind cuWind, ISteeringWind f8Wind, ISteeringWind objWind,
            int mapCells = AdvectMap.DefaultCells)
        {
            if (cuWind == null) throw new ArgumentNullException("cuWind");
            if (f8Wind == null) throw new ArgumentNullException("f8Wind");
            if (objWind == null) throw new ArgumentNullException("objWind");
            if (!(radiusM > 0.0)) throw new ArgumentOutOfRangeException("radiusM");
            Seed = seed;
            Body = body;
            RadiusM = radiusM;
            this.cuWind = cuWind;
            this.f8Wind = f8Wind;
            this.objWind = objWind;
            this.mapCells = mapCells;
            Tracks = new AdvectTracks(objWind, radiusM);
        }

        internal ISteeringWind WindOf(AdvectGroup g)
        {
            switch (g)
            {
                case AdvectGroup.Cu: return cuWind;
                case AdvectGroup.F8: return f8Wind;
                default: throw new ArgumentException("group " + g + " has no field wind here (G-OBJ: Tracks)", "g");
            }
        }

        // THE WIND OF A PHASE (P21; P10-v4 2.5 OWNERSHIP OF THE MAP: "F12 builds it from F2's skeleton steering wind (I1 time-interpolated
        // winds in R0-R3, the skeleton in W)"): a MAP group's phase taken in the warp tier W integrates the skeleton steering wind (the wind
        // G-OBJ's tracks follow, so the fine pattern and the listed systems move alike); in R0-R3, and for G-F8 in any class, the group's own.
        internal ISteeringWind WindOf(AdvectPhase p)
        {
            if (p.Warp && AdvectGroups.Mode(p.Group) == AdvectMode.Map) return objWind;
            return WindOf(p.Group);
        }

        // The two phases of a field group at ut. cls and rate: I12's RateClass and FilteredRate (the W stretch, P10-v4 2.2).
        internal void Phases(AdvectGroup g, double ut, RateClass cls, double rate, out AdvectPhase p0, out AdvectPhase p1)
        {
            CheckUt(ut);
            int m = AdvectGroups.Stretch(AdvectGroups.PhaseSeconds(g), cls, rate);
            bool warp = cls == RateClass.W;
            p0 = AdvectPhase.At(g, 0, ut, m, warp);
            p1 = AdvectPhase.At(g, 1, ut, m, warp);
        }

        // The same from P15's I12 record (P10-v4 5 "a copy travels with every worker/GPU request"): WeatherUt, RateClass and the rate the
        // class follows (FilteredRate, or s x FilteredRate under the viewer's speed control, as TimeCore feeds RateClassTracker). Advect()
        // reads no global clock; the caller passes the record of its frame.
        internal void Phases(AdvectGroup g, TimeRecord time, out AdvectPhase p0, out AdvectPhase p1)
        {
            Phases(g, time.WeatherUt, time.RateClass, ClassRate(time), out p0, out p1);
        }

        internal static double ClassRate(TimeRecord time)
        {
            return double.IsNaN(time.Speed) ? time.FilteredRate : time.Speed * time.FilteredRate;
        }

        // O_p for one octave (m, east and north in the phase frame), in double; the consumer reduces it modulo the octave's period.
        internal void Origin(AdvectPhase p, int octave, out double eastM, out double northM)
        {
            long key = ((long)p.Group << 16) | ((long)p.Stretch << 1) | (long)p.Index;
            var rng = UnitRandom.For(Seed, Body, key, p.Number, octave);
            eastM = (rng.Next() - 0.5) * OriginSpanM;
            northM = (rng.Next() - 0.5) * OriginSpanM;
        }

        // The displacement at the camera's material point since the phase start (m, east and north in the camera's tangent frame): the
        // backward trajectory from the camera at ut to t_p, D = camera - X(t_p) (P10-v4 2.5 "Group G-F8: D at the camera's material point,
        // CPU double, per phase"; the same point gives a map group's D_cam). Pure in (camera, ut, t_p).
        internal void CameraPoint(AdvectPhase p, Vec3d camera, double ut, out double eastM, out double northM)
        {
            CheckUt(ut);
            CheckInPhase(p, ut);
            ISteeringWind w = WindOf(p);
            Vec3d c = camera.Normalized();
            // backward from age UT - t_p to age 0; step lengths and step times formed from the ages (P16-CHECK F5)
            double age = ut - p.Start;
            Vec3d x0 = Trajectory.IntegrateAges(w, RadiusM, c, p.Start, age, 0.0, Trajectory.Substeps(age, Trajectory.StepLimit(w)));
            Vec3d d = -Sphere.Log(c, x0, RadiusM);
            Sphere.ToEastNorth(c, d, out eastM, out northM);
        }

        // The map of a map-mode group's phase (memoised; the same phase gives the same map object while it is kept).
        internal AdvectMap Map(AdvectPhase p)
        {
            if (AdvectGroups.Mode(p.Group) != AdvectMode.Map) throw new ArgumentException("group " + p.Group + " has no map mode", "p");
            lock (gate)
            {
                for (LinkedListNode<AdvectMap> n = maps.First; n != null; n = n.Next)
                {
                    AdvectPhase q = n.Value.Phase;
                    if (q.Group == p.Group && q.Index == p.Index && q.Number == p.Number && q.Stretch == p.Stretch && q.Warp == p.Warp)
                    {
                        maps.Remove(n);
                        maps.AddFirst(n);
                        return n.Value;
                    }
                }
                var m = new AdvectMap(WindOf(p), RadiusM, p, mapCells);
                maps.AddFirst(m);
                while (maps.Count > MapMemo) maps.RemoveLast();
                return m;
            }
        }

        // The rigid frames of the given rotating systems over a phase (for AdvectMap.Inverse).
        internal List<RigidFrame> Frames(IList<WeatherEntity> systems, AdvectPhase p, double ut)
        {
            var list = new List<RigidFrame>();
            if (systems == null) return list;
            for (int k = 0; k < systems.Count; k++)
            {
                RigidFrame f;
                if (Tracks.TryFrame(systems[k], p.Start, p.Length, ut, out f)) list.Add(f);
            }
            return list;
        }

        // value modulo period, centred in [-period / 2, period / 2] (the per-octave reduction in double; P10-v4 2.5 "reduced modulo each
        // octave's period per octave")
        internal static double WrapCentred(double value, double period)
        {
            if (!(period > 0.0)) throw new ArgumentOutOfRangeException("period");
            return value - period * Math.Round(value / period);
        }

        private static void CheckUt(double ut)
        {
            if (double.IsNaN(ut) || double.IsInfinity(ut)) throw new ArgumentOutOfRangeException("ut", "UT not finite");
        }

        private static void CheckInPhase(AdvectPhase p, double ut)
        {
            if (ut < p.Start || ut > p.Start + p.Length)
                throw new ArgumentOutOfRangeException("ut", "UT " + ut.ToString("R") + " outside phase " + p.Number + " of " + p.Group);
        }
    }
}
