using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.TimeBase;

namespace ReDefinition.Tests.Atmospheres.AdvectionTests
{
    // inside the namespace: a referenced game assembly has a global-namespace Trajectory, which would win over a file-level using
    using ReDefinition.Atmospheres.Advection;

    // S0 P16 ADVECT() (P10-v4 2.5, WP4 purity harness, WP8, A1; INTEGRATION C5 + amendment; D8; D-FIELD-1). Done criterion (S0-PLAN P16):
    // "P10 A1 subset: bitwise equal over 10 000 random-order lattice UTs incl. 1e9 s; injected counter caught". The other tests check the
    // plan's definitions: group table, phases and raw weights, the one displacement definition (RK2 accuracy), map mode (identity at t_p,
    // Newton inverse residual, rigid frames), object mode (fixed 300 s steps from birth, memo transparency), camera-point mode, origins,
    // and time in double (the same phase age at UT 1e9 gives the same bits as near 0).
    [TestClass]
    public class P16AdvectTests
    {
        private const double Kerbin = 600000.0;

        // A smooth, time-dependent steering wind for the tests (pure; polynomial in the position, one sine pair of time). |grad u| is bounded
        // by about (12 + 8 + 6) x 2 / r.
        private sealed class TestWind : ISteeringWind
        {
            private readonly double r, scale;

            // scale: the amplitude factor (1: up to ~26 m/s; the W tests use a smoother field, as the skeleton steering wind is under W,
            // P10-v4 2.5 "div ~4e-6 1/s", so that deformation x T_eff stays < 1 and the map is invertible)
            internal TestWind(double radiusM, double scale = 1.0)
            {
                r = radiusM;
                this.scale = scale;
            }

            public void Velocity(Vec3d p, double ut, out double eastMs, out double northMs)
            {
                double rxy = Math.Sqrt(p.X * p.X + p.Y * p.Y);
                double c = Math.Cos(2e-5 * ut), s = Math.Sin(2e-5 * ut);
                eastMs = scale * rxy * (12.0 + 8.0 * (p.X * c + p.Y * s));
                northMs = scale * rxy * 6.0 * (p.Y * Math.Cos(1.3e-5 * ut) - p.X * p.Z);
            }

            public double GradientBound { get { return scale * 52.0 / r; } }
        }

        // The interpolation bar between lattice nodes (Claude): 1 % of the map lattice spacing (pi / 2 / 64 x 600 km = 14.7 km -> 147 m),
        // far below the plan's consumer bars (O3 0.5 grid-L0 texel = 1 850 m; A6 1 L0 texel).
        private static readonly double LatticeBarM = 0.01 * (0.5 * Math.PI / AdvectMap.DefaultCells) * Kerbin;

        // Solid-body rotation about the polar axis: east = Omega r cos(lat); the exact trajectory is a latitude circle at rate Omega.
        private sealed class SolidBodyWind : ISteeringWind
        {
            internal readonly double Omega;
            private readonly double r;

            internal SolidBodyWind(double equatorSpeedMs, double radiusM)
            {
                r = radiusM;
                Omega = equatorSpeedMs / radiusM;
            }

            public void Velocity(Vec3d p, double ut, out double eastMs, out double northMs)
            {
                eastMs = Omega * r * Math.Sqrt(p.X * p.X + p.Y * p.Y);
                northMs = 0.0;
            }

            public double GradientBound { get { return Omega; } }
        }

        // THE INJECTED STATIC COUNTER (P10-v4 T1a "injected static counter not caught" = fail): a wind whose value depends on how often it
        // was called before (hidden state accumulated over calls). The harness must report it.
        private sealed class InjectedCounterWind : ISteeringWind
        {
            internal static long Calls;
            private readonly ISteeringWind inner;

            internal InjectedCounterWind(ISteeringWind inner)
            {
                this.inner = inner;
            }

            public void Velocity(Vec3d p, double ut, out double eastMs, out double northMs)
            {
                inner.Velocity(p, ut, out eastMs, out northMs);
                Calls++;
                eastMs += 1e-9 * (Calls % 1024);
            }

            public double GradientBound { get { return inner.GradientBound; } }
        }

        // ---------------------------------------------------------------- the purity harness (P10-v4 WP4, A1)

        // (internal: P18's skeleton tests run the same harness)
        internal sealed class PurityResult
        {
            internal int Uts;
            internal long Values;
            internal int MismatchedUts;
            internal long MismatchedValues;
            internal double FirstMismatchUt = double.NaN;
            internal double SequentialMs, RandomMs;
        }

        // One fresh instance evaluates the UTs in ascending order, another fresh instance in a random order; every output value is compared
        // bitwise per UT. evaluate(instance, canonical index, ut) returns the output values as raw 64-bit patterns.
        internal static PurityResult RunPurity<T>(Func<T> fresh, Func<T, int, double, ulong[]> evaluate, double[] sortedUts, ulong shuffleSeed)
        {
            int n = sortedUts.Length;
            var seq = new ulong[n][];
            var rnd = new ulong[n][];
            var sw = Stopwatch.StartNew();
            T a = fresh();
            for (int i = 0; i < n; i++) seq[i] = evaluate(a, i, sortedUts[i]);
            double seqMs = sw.Elapsed.TotalMilliseconds;
            int[] order = Enumerable.Range(0, n).ToArray();
            var rng = new UnitRandom(shuffleSeed);
            for (int i = n - 1; i > 0; i--)
            {
                int j = rng.Integer(0, i + 1);
                int t = order[i];
                order[i] = order[j];
                order[j] = t;
            }
            sw.Restart();
            T b = fresh();
            foreach (int i in order) rnd[i] = evaluate(b, i, sortedUts[i]);
            double rndMs = sw.Elapsed.TotalMilliseconds;
            var res = new PurityResult { Uts = n, SequentialMs = seqMs, RandomMs = rndMs };
            for (int i = 0; i < n; i++)
            {
                bool bad = seq[i].Length != rnd[i].Length;
                int m = Math.Min(seq[i].Length, rnd[i].Length);
                res.Values += m;
                for (int k = 0; k < m; k++)
                {
                    if (seq[i][k] != rnd[i][k])
                    {
                        bad = true;
                        res.MismatchedValues++;
                    }
                }
                if (bad)
                {
                    res.MismatchedUts++;
                    if (double.IsNaN(res.FirstMismatchUt)) res.FirstMismatchUt = sortedUts[i];
                }
            }
            return res;
        }

        // 10 000 lattice UTs (t_k = k x 600 s) incl. 0, 1e6 s and 1e9 s (the two are named by the plan; they are not lattice multiples and
        // are added as they are), 300 consecutive lattice UTs from 0 and 300 ending at 1e9 (phase borders, the warm memo), the rest drawn
        // from k in [0, 1 666 666].
        internal static double[] LatticeUts(int count)
        {
            var set = new HashSet<double> { 0.0, 1e6, 1e9 };
            for (long k = 0; k < 300; k++) set.Add(k * 600.0);
            long top = (long)Math.Floor(1e9 / 600.0);
            for (long k = top - 299; k <= top; k++) set.Add(k * 600.0);
            var rng = new UnitRandom(0x16A1UL);
            while (set.Count < count) set.Add(Math.Floor(rng.Next() * (top + 1)) * 600.0);
            double[] uts = set.ToArray();
            Array.Sort(uts);
            return uts;
        }

        private static readonly Vec3d[] Cameras = { Sphere.FromLatLon(-0.1, -74.6), Sphere.FromLatLon(41.0, 120.0) };
        // map lookups: near the S0 place and near a cube corner (three faces meet)
        private static readonly Vec3d[] MapPoints = { Sphere.FromLatLon(-0.2, -74.0), Sphere.FromLatLon(35.2, 44.9) };

        // A synthetic weather-entity catalogue that is a pure function of the UT (P2's catalogue is P18's): systems born every 50 400 s
        // living 151 200 s (P10-v4: systems live <= 151 200 s), cells born every 600 s living 1 800 s (cells <= 1 800 s). Never drawn
        // (D-FIELD-1): only their tracks are evaluated.
        private static List<WeatherEntity> EntitiesAt(double ut)
        {
            var list = new List<WeatherEntity>();
            long ms = (long)Math.Floor((ut - 777.0) / 50400.0);
            for (long k = 0; k < 2; k++)
            {
                long m = ms - k;
                var e = Entity(m, m * 50400.0 + 777.0, 151200.0, 2.0 * Math.PI / 40000.0, 300000.0);
                if (AdvectTracks.Alive(e, ut)) list.Add(e);
            }
            long mc = (long)Math.Floor((ut - 123.0) / 600.0);
            for (long k = 0; k < 3; k++)
            {
                long m = mc - k;
                var e = Entity(1000000000000L + m, m * 600.0 + 123.0, 1800.0, 0.0, 0.0);
                if (AdvectTracks.Alive(e, ut)) list.Add(e);
            }
            return list;
        }

        private static WeatherEntity Entity(long id, double birth, double life, double omega, double radius)
        {
            var r = UnitRandom.For(0xCE11UL, id);
            return new WeatherEntity
            {
                Id = id,
                BirthUt = birth,
                LifeSeconds = life,
                BirthAnchor = Sphere.FromLatLon(r.Uniform(-60.0, 60.0), r.Uniform(-180.0, 180.0)),
                AngularRate = omega,
                RadiusM = radius,
            };
        }

        private static Advect NewAdvect(Func<ISteeringWind> wind)
        {
            return new Advect(0x5EEDUL, 1, Kerbin, wind(), wind(), wind());
        }

        private static void Add(List<ulong> o, double v)
        {
            o.Add((ulong)BitConverter.DoubleToInt64Bits(v));
        }

        // Everything Advect() gives at a UT: phases, weights and origins of G-CU and G-F8 at 1x and 100 000x (W), the camera-point
        // displacement, map-mode lookups of both G-CU phases (with a rigid frame where a system covers the point), and every alive entity's
        // track. The W camera points and the W map are evaluated on every 10th / 50th canonical UT (cost; the same UTs in both orders).
        private static ulong[] EvaluateAdvect(Advect a, int index, double ut)
        {
            var o = new List<ulong>();
            var groups = new[] { AdvectGroup.Cu, AdvectGroup.F8 };
            var classes = new[] { RateClass.R0, RateClass.W };
            var rates = new[] { 1.0, 100000.0 };
            List<WeatherEntity> entities = EntitiesAt(ut);
            foreach (AdvectGroup g in groups)
            {
                for (int c = 0; c < classes.Length; c++)
                {
                    AdvectPhase p0, p1;
                    a.Phases(g, ut, classes[c], rates[c], out p0, out p1);
                    foreach (AdvectPhase p in new[] { p0, p1 })
                    {
                        o.Add((ulong)p.Number);
                        o.Add((ulong)p.Stretch);
                        Add(o, p.Start);
                        Add(o, p.Length);
                        Add(o, p.Weight);
                        for (int oct = 0; oct < 3; oct++)
                        {
                            double oe, on;
                            a.Origin(p, oct, out oe, out on);
                            Add(o, oe);
                            Add(o, on);
                        }
                        if (classes[c] == RateClass.W && index % 10 != 0) continue;
                        for (int k = 0; k < (classes[c] == RateClass.W ? 1 : Cameras.Length); k++)
                        {
                            double de, dn;
                            a.CameraPoint(p, Cameras[k], ut, out de, out dn);
                            Add(o, de);
                            Add(o, dn);
                        }
                        if (g != AdvectGroup.Cu) continue;
                        if (classes[c] == RateClass.W && index % 50 != 0) continue;
                        AdvectMap map = a.Map(p);
                        List<RigidFrame> frames = a.Frames(entities.Where(e => e.RadiusM > 0.0).ToList(), p, ut);
                        for (int k = 0; k < (classes[c] == RateClass.W ? 1 : MapPoints.Length); k++)
                        {
                            double de, dn;
                            InverseStats st;
                            map.Displacement(MapPoints[k], ut, null, out de, out dn, out st);
                            Add(o, de);
                            Add(o, dn);
                            o.Add((ulong)st.Iterations);
                            Add(o, st.ResidualM);
                        }
                        if (frames.Count > 0)
                        {
                            // a point inside the first system's frame (its centre now, moved 100 km east)
                            Vec3d x = Sphere.Move(frames[0].CentreNow, Sphere.East(frames[0].CentreNow), 100000.0, Kerbin);
                            double de, dn;
                            InverseStats st;
                            map.Displacement(x, ut, frames, out de, out dn, out st);
                            Add(o, de);
                            Add(o, dn);
                            Add(o, st.RigidWeight);
                        }
                    }
                }
            }
            foreach (WeatherEntity e in entities)
            {
                TrackState s;
                if (!a.Tracks.TryTrack(e, ut, out s)) continue;
                o.Add((ulong)e.Id);
                Add(o, s.Position.X);
                Add(o, s.Position.Y);
                Add(o, s.Position.Z);
                Add(o, s.EastMs);
                Add(o, s.NorthMs);
                Add(o, s.FrameAngle);
            }
            return o.ToArray();
        }

        [TestMethod]
        public void A1TheAdvectOutputsAreBitwiseEqualOverTenThousandRandomOrderLatticeUts()
        {
            double[] uts = LatticeUts(10000);
            Assert.AreEqual(10000, uts.Length);
            Assert.IsTrue(uts.Contains(0.0) && uts.Contains(1e6) && uts.Contains(1e9), "0, 1e6 and 1e9 s are in the set");
            PurityResult r = RunPurity(() => NewAdvect(() => new TestWind(Kerbin)), EvaluateAdvect, uts, 0xA1UL);
            Console.WriteLine("A1: " + r.Uts + " UTs, " + r.Values + " values compared bitwise, mismatched UTs " + r.MismatchedUts + ", values " +
                              r.MismatchedValues + "; sequential " + r.SequentialMs.ToString("0") + " ms, random order " + r.RandomMs.ToString("0") + " ms");
            Assert.IsTrue(r.Values > 10000L * 50L, "every UT gave its outputs (" + r.Values + ")");
            Assert.AreEqual(0, r.MismatchedUts, "first mismatch at UT " + r.FirstMismatchUt.ToString("R"));
        }

        [TestMethod]
        public void A1TheInjectedStaticCounterIsCaught()
        {
            double[] uts = LatticeUts(10000).Where((u, i) => i % 10 == 0).ToArray();
            InjectedCounterWind.Calls = 0;
            PurityResult r = RunPurity(() => NewAdvect(() => new InjectedCounterWind(new TestWind(Kerbin))), EvaluateAdvect, uts, 0xA1UL);
            Console.WriteLine("A1 injected counter: " + r.Uts + " UTs, mismatched UTs " + r.MismatchedUts + ", values " + r.MismatchedValues + " of " + r.Values);
            Assert.IsTrue(r.MismatchedUts > 0, "the harness reports the injected counter");
        }

        // ---------------------------------------------------------------- group table and phases

        [TestMethod]
        public void TheGroupTableHoldsThePlansValues()
        {
            Assert.AreEqual(3600.0, AdvectGroups.PhaseSeconds(AdvectGroup.Cu));
            Assert.AreEqual(120.0, AdvectGroups.PhaseSeconds(AdvectGroup.F8));
            Assert.AreEqual(300.0, AdvectGroups.TrackStepSeconds);
            Assert.AreEqual(AdvectMode.Map, AdvectGroups.Mode(AdvectGroup.Cu));
            Assert.AreEqual(AdvectMode.CameraPoint, AdvectGroups.Mode(AdvectGroup.F8));
            Assert.AreEqual(AdvectMode.Track, AdvectGroups.Mode(AdvectGroup.Obj));
            bool threw = false;
            try { AdvectGroups.PhaseSeconds(AdvectGroup.Obj); }
            catch (ArgumentException) { threw = true; }
            Assert.IsTrue(threw, "G-OBJ has no phases (C5 amendment)");
        }

        [TestMethod]
        public void ThePhasesAreStaggeredWithRawTriangularWeightsThatSumToOne()
        {
            var rng = new UnitRandom(7UL);
            var uts = new List<double> { 0.0, 1800.0, 3600.0, 1e9, 1e9 + 0.25, 999999000.0 };
            for (int i = 0; i < 5000; i++) uts.Add(rng.Uniform(0.0, 1.2e9));
            foreach (AdvectGroup g in new[] { AdvectGroup.Cu, AdvectGroup.F8 })
            {
                double t = AdvectGroups.PhaseSeconds(g);
                foreach (double ut in uts)
                {
                    AdvectPhase p0 = AdvectPhase.At(g, 0, ut, 0), p1 = AdvectPhase.At(g, 1, ut, 0);
                    foreach (AdvectPhase p in new[] { p0, p1 })
                    {
                        Assert.IsTrue(p.Start <= ut && ut < p.Start + t, g + " phase " + p.Index + " brackets UT " + ut.ToString("R"));
                        Assert.AreEqual(p.Number * t + p.Index * 0.5 * t, p.Start, 0.0, "t_p = k T + p T / 2");
                        Assert.IsTrue(p.Weight >= 0.0 && p.Weight <= 1.0);
                    }
                    Assert.AreEqual(1.0, p0.Weight + p1.Weight, 1e-12, "w_0 + w_1 = 1 at " + ut.ToString("R"));
                }
            }
            AdvectPhase s = AdvectPhase.At(AdvectGroup.Cu, 0, 1800.0, 0);
            Assert.AreEqual(1.0, s.Weight, 0.0, "phase 0 peaks at its middle");
            Assert.AreEqual(0.0, AdvectPhase.At(AdvectGroup.Cu, 0, 3600.0, 0).Weight, 0.0, "and is 0 at its start");
        }

        [TestMethod]
        public void UnderTheWarpTierThePhaseIsStretchedToHalfASecondReal()
        {
            // P10-v4 2.2: G-CU at 100 000x: T_eff = 3 600 x 2^4 = 57 600 s; R0..R3 never stretch
            Assert.AreEqual(4, AdvectGroups.Stretch(3600.0, RateClass.W, 100000.0));
            Assert.AreEqual(1, AdvectGroups.Stretch(3600.0, RateClass.W, 10000.0));
            Assert.AreEqual(0, AdvectGroups.Stretch(3600.0, RateClass.R2, 1000.0));
            Assert.AreEqual(0, AdvectGroups.Stretch(3600.0, RateClass.R0, 1.0));
            foreach (double rate in new[] { 4000.0, 10000.0, 100000.0, 1e6, 1e7 })
            {
                foreach (double t in new[] { 3600.0, 120.0 })
                {
                    int m = AdvectGroups.Stretch(t, RateClass.W, rate);
                    double te = t * Math.Pow(2.0, m);
                    Assert.IsTrue(te >= 0.5 * rate, "T_eff >= 0.5 s real x rate");
                    Assert.IsTrue(m == 0 || te / 2.0 < 0.5 * rate, "m is the smallest");
                }
            }
            var a = NewAdvect(() => new TestWind(Kerbin));
            AdvectPhase p0, p1;
            a.Phases(AdvectGroup.Cu, 1e9, RateClass.W, 100000.0, out p0, out p1);
            Assert.AreEqual(57600.0, p0.Length);
            Assert.AreEqual(57600.0, p1.Length);
            // from P15's I12 record: WeatherUt, RateClass and the class rate (s x FilteredRate under the viewer's speed control)
            var rec = new TimeRecord { WeatherUt = 1e9, RateClass = RateClass.W, FilteredRate = 1.0, Speed = 100000.0 };
            AdvectPhase r0, r1;
            a.Phases(AdvectGroup.Cu, rec, out r0, out r1);
            Assert.AreEqual(p0.Start, r0.Start);
            Assert.AreEqual(57600.0, r0.Length);
            rec.Speed = double.NaN;
            rec.FilteredRate = 100000.0;
            a.Phases(AdvectGroup.Cu, rec, out r0, out r1);
            Assert.AreEqual(57600.0, r1.Length);
        }

        [TestMethod]
        public void ThePhaseOriginIsACounterBasedHashPerPhaseAndOctave()
        {
            var a = NewAdvect(() => new TestWind(Kerbin));
            var b = NewAdvect(() => new TestWind(Kerbin));
            AdvectPhase p0, p1;
            a.Phases(AdvectGroup.Cu, 123456.0, RateClass.R0, 1.0, out p0, out p1);
            double e0, n0, e1, n1, e2, n2, eb, nb;
            a.Origin(p0, 0, out e0, out n0);
            a.Origin(p1, 0, out e1, out n1);
            a.Origin(p0, 1, out e2, out n2);
            b.Origin(p0, 0, out eb, out nb);
            Assert.AreEqual(e0, eb, 0.0, "same seed, body, group, phase, octave: same origin");
            Assert.AreEqual(n0, nb, 0.0);
            Assert.AreNotEqual(e0, e1, "the two phases differ");
            Assert.AreNotEqual(e0, e2, "the octaves differ");
            Assert.IsTrue(Math.Abs(e0) <= Advect.OriginSpanM / 2 && Math.Abs(n0) <= Advect.OriginSpanM / 2);
            var other = new Advect(0x5EEEUL, 1, Kerbin, new TestWind(Kerbin), new TestWind(Kerbin), new TestWind(Kerbin));
            double eo, no;
            other.Origin(p0, 0, out eo, out no);
            Assert.AreNotEqual(e0, eo, "another seed, another origin");
            // the per-octave reduction in double: exact multiples of the period are removed, the remainder is centred
            foreach (double v in new[] { 0.0, 123.25, -5000.5, 1.728e6, 3e10 + 0.125 })
            {
                double w = Advect.WrapCentred(v, 512.0);
                Assert.IsTrue(Math.Abs(w) <= 256.0);
                double k = (v - w) / 512.0;
                Assert.AreEqual(Math.Round(k), k, 0.0, "v - wrap is a whole number of periods (" + v + ")");
            }
        }

        // ---------------------------------------------------------------- the one displacement definition

        [TestMethod]
        public void TheRk2TrajectoryMeetsTheExactSolidBodyRotationWithinOneMetre()
        {
            // P10-v4 2.5: the residual of the Lagrangian definition is RK2's truncation error, O(h^3 |grad u|^2 |u|), "< 1 m at h = 300 s"
            // (a local, per-step bound). Here a solid-body rotation of 30 m/s at the equator (|grad u| = 5e-5 1/s, above the plan's 4e-5):
            // the LOCAL error (one 300 s step from the exact start, span 300 s) < 1 m (the plan's bound); the GLOBAL error over any span here
            // within O3's 0.5 grid-L0 texel (1 850 m); the mean per step (global / steps) is printed for information only. On the equator (a
            // great circle) the step is exact.
            var w = new SolidBodyWind(30.0, Kerbin);
            foreach (double lat in new[] { 0.0, 30.0, 60.0, -75.0 })
            {
                foreach (double span in new[] { 300.0, 3600.0, 57600.0 })
                {
                    Vec3d p0 = Sphere.FromLatLon(lat, 10.0);
                    Vec3d p1 = Trajectory.Integrate(w, Kerbin, p0, 1e9, 1e9 + span);
                    Vec3d exact = Sphere.FromLatLon(lat, 10.0 + w.Omega * span * 180.0 / Math.PI);
                    double err = Sphere.Distance(p1, exact, Kerbin);
                    double steps = span / 300.0;
                    Console.WriteLine("solid body lat " + lat + " span " + span + " s: global error " + err.ToString("0.000e0") + " m, mean per step (global / steps) " + (err / steps).ToString("0.000e0") + " m");
                    if (span == 300.0) Assert.IsTrue(err < 1.0, "local error of one 300 s step, lat " + lat + ": " + err + " m");
                    Assert.IsTrue(err < 1850.0, "global error within O3's 0.5 grid-L0 texel, lat " + lat + ", span " + span + ": " + err + " m");
                    if (lat == 0.0) Assert.IsTrue(err < 1e-6, "exact on the equator");
                }
            }
        }

        [TestMethod]
        public void TheSubstepRuleIsMinOf300SecondsAndATenthOverTheGradient()
        {
            Assert.AreEqual(300.0, Trajectory.StepLimit(new TestWind(Kerbin)));
            Assert.AreEqual(100.0, Trajectory.StepLimit(new SolidBodyWind(0.001 * Kerbin, Kerbin)), 1e-9);
            Assert.AreEqual(12, Trajectory.Substeps(3600.0, 300.0));
            Assert.AreEqual(13, Trajectory.Substeps(3600.5, 300.0));
            Assert.AreEqual(0, Trajectory.Substeps(0.0, 300.0));
        }

        // ---------------------------------------------------------------- map mode

        [TestMethod]
        public void TheMapIsTheIdentityAtThePhaseStartAndFollowsAUniformBandWind()
        {
            var band = new UniformBandWind(7.0, 0.0, Kerbin);
            AdvectPhase p = AdvectPhase.At(AdvectGroup.Cu, 0, 1e9 + 10.0, 0);
            var map = new AdvectMap(band, Kerbin, p);
            Vec3d x = Sphere.FromLatLon(0.0, -74.0);
            Assert.IsTrue(Sphere.Distance(map.Forward(x, p.Start), x, Kerbin) < 1e-6, "identity at t_p");
            double age = 1800.0;
            double de, dn;
            InverseStats st;
            map.Displacement(x, p.Start + age, null, out de, out dn, out st);
            Assert.IsTrue(st.Converged);
            Assert.AreEqual(7.0 * age, de, 1.0, "D = u (UT - t_p) on the equator, east");
            Assert.AreEqual(0.0, dn, 1.0, "north");
        }

        [TestMethod]
        public void TheMapReproducesSolidBodyRotationAndItsNodesFollowTheDefinition()
        {
            var w = new SolidBodyWind(30.0, Kerbin);
            AdvectPhase p = AdvectPhase.At(AdvectGroup.Cu, 1, 5e8, 0);
            var map = new AdvectMap(w, Kerbin, p);
            var rng = new UnitRandom(11UL);
            double maxErr = 0.0, maxNode = 0.0;
            for (int i = 0; i < 200; i++)
            {
                Vec3d x0 = Sphere.FromLatLon(rng.Uniform(-80.0, 80.0), rng.Uniform(-180.0, 180.0));
                double ut = p.Start + rng.Uniform(0.0, p.Length);
                double lat, lon;
                Sphere.ToLatLon(x0, out lat, out lon);
                Vec3d exact = Sphere.FromLatLon(lat, lon + w.Omega * (ut - p.Start) * 180.0 / Math.PI);
                double err = Sphere.Distance(map.Forward(x0, ut), exact, Kerbin);
                maxErr = Math.Max(maxErr, err);
                Assert.IsTrue(err < LatticeBarM, "forward map vs exact rotation: " + err + " m");
                // at a node the map is the node's trajectory (the definition, RK2 from t_p): only the Hermite time interpolation remains
                int f = i % 6, ni = (int)(rng.Next() * 65), nj = (int)(rng.Next() * 65);
                Vec3d node = map.NodeStart(f, ni, nj);
                Vec3d defNode = Trajectory.Integrate(w, Kerbin, node, p.Start, ut);
                double errNode = Sphere.Distance(map.Forward(node, ut), defNode, Kerbin);
                maxNode = Math.Max(maxNode, errNode);
                Assert.IsTrue(errNode < 1.0, "at a node vs the definition: " + errNode + " m");
            }
            Console.WriteLine("solid body map: max error between nodes " + maxErr.ToString("0.000") + " m (bar " + LatticeBarM.ToString("0") + " m), at nodes " + maxNode.ToString("0.000e0") + " m");
            // a node's snapshot is the RK2 trajectory of its start point (the definition): against one direct integration from t_p to s_j
            // with the same substep length (the segments' substeps joined); only rounding of the step times differs
            int seg = Trajectory.Substeps(map.SegmentSeconds, Trajectory.StepLimit(w));
            for (int snap = 1; snap < AdvectMap.Snapshots; snap++)
            {
                Vec3d node = map.NodeSnapshot(2, 17, 40, snap);
                Vec3d direct = Trajectory.Integrate(w, Kerbin, map.NodeStart(2, 17, 40), p.Start, map.SnapshotTime(snap), snap * seg);
                Assert.IsTrue(Sphere.Distance(node, direct, Kerbin) < 1e-3, "snapshot " + snap);
            }
        }

        [TestMethod]
        public void TheNewtonInverseConvergesBelowAMillimetreEverywhere()
        {
            // A14 "map inverse converges (residual < 1 m) at every pixel": random points incl. both poles and a cube corner, random UT in
            // the phase, 1x (3 600 s) and W (57 600 s)
            var rng = new UnitRandom(13UL);
            int maxIt = 0;
            double maxRes = 0.0, sumIt = 0.0;
            int count = 0;
            foreach (int m in new[] { 0, 4 })
            {
                var w = new TestWind(Kerbin, m == 0 ? 1.0 : 0.15);
                AdvectPhase p = AdvectPhase.At(AdvectGroup.Cu, 0, 1e9, m);
                var map = new AdvectMap(w, Kerbin, p);
                var pts = new List<Vec3d> { new Vec3d(0, 0, 1), new Vec3d(0, 0, -1), new Vec3d(1, 1, 1).Normalized() };
                for (int i = 0; i < 150; i++) pts.Add(new Vec3d(rng.Normal(), rng.Normal(), rng.Normal()).Normalized());
                foreach (Vec3d x in pts)
                {
                    double ut = p.Start + rng.Uniform(0.0, p.Length);
                    InverseStats st;
                    Vec3d x0 = map.Inverse(x, ut, null, out st);
                    Assert.IsTrue(st.Converged, "residual " + st.ResidualM + " m after " + st.Iterations);
                    Assert.IsTrue(Sphere.Distance(map.Forward(x0, ut), x, Kerbin) < 1e-3);
                    maxIt = Math.Max(maxIt, st.Iterations);
                    maxRes = Math.Max(maxRes, st.ResidualM);
                    sumIt += st.Iterations;
                    count++;
                }
            }
            Console.WriteLine("Newton inverse: " + count + " points, mean iterations " + (sumIt / count).ToString("0.00") + ", max " + maxIt + ", max residual " + maxRes.ToString("0.0e0") + " m");
            Assert.IsTrue(maxIt <= AdvectMap.NewtonMaxIterations);
        }

        [TestMethod]
        public void InsideASystemTheRigidFrameReplacesTheMapWithASmoothWeight()
        {
            var w = new TestWind(Kerbin);
            AdvectPhase p = AdvectPhase.At(AdvectGroup.Cu, 0, 7200.0 + 100.0, 0);
            var map = new AdvectMap(w, Kerbin, p);
            double ut = p.Start + 2000.0;
            var fr = new RigidFrame
            {
                CentreStart = Sphere.FromLatLon(20.0, 30.0),
                CentreNow = Sphere.FromLatLon(20.3, 30.5),
                SpinAngle = 2.0 * Math.PI * 2000.0 / 40000.0,
                RadiusM = 300000.0,
            };
            var frames = new List<RigidFrame> { fr };
            // inside the inner half: exactly the rigid inverse; rigid forward of it returns x
            Vec3d inside = Sphere.Move(fr.CentreNow, Sphere.North(fr.CentreNow), 100000.0, Kerbin);
            InverseStats st;
            Vec3d x0 = map.Inverse(inside, ut, frames, out st);
            Assert.AreEqual(1.0, st.RigidWeight, 0.0);
            Vec3d rigid = AdvectMap.RigidInverse(fr, inside);
            Assert.IsTrue(Sphere.Distance(x0, rigid, Kerbin) < 1e-6);
            Vec3d back = Sphere.Carry(fr.CentreStart, fr.CentreNow, Sphere.Rotate(x0, fr.CentreStart, fr.SpinAngle));
            Assert.IsTrue(Sphere.Distance(back, inside, Kerbin) < 1e-6, "the rigid frame turns about its centre and moves with it");
            // outside the radius: the Lagrangian inverse
            Vec3d outside = Sphere.Move(fr.CentreNow, Sphere.East(fr.CentreNow), 400000.0, Kerbin);
            InverseStats so, sl;
            Vec3d xo = map.Inverse(outside, ut, frames, out so);
            Vec3d xl = map.Inverse(outside, ut, null, out sl);
            Assert.AreEqual(0.0, so.RigidWeight);
            Assert.IsTrue(Sphere.Distance(xo, xl, Kerbin) == 0.0);
            // the weight falls monotonically and continuously from 1 to 0 over the outer half
            double last = 1.0;
            for (double d = 0.0; d <= 320000.0; d += 2000.0)
            {
                double wgt = AdvectMap.RigidWeight(fr, Sphere.Move(fr.CentreNow, Sphere.East(fr.CentreNow), d, Kerbin), Kerbin);
                Assert.IsTrue(wgt <= last + 1e-12 && last - wgt < 0.05, "d " + d);
                last = wgt;
            }
            Assert.AreEqual(0.0, last);
        }

        // ---------------------------------------------------------------- object (track) mode

        [TestMethod]
        public void ATrackIsFixed300SecondStepsFromBirthAndTheMemoIsTransparent()
        {
            var w = new TestWind(Kerbin);
            var e = Entity(42, 1e9 - 100000.0, 151200.0, 0.0, 0.0);
            var warm = new AdvectTracks(w, Kerbin);
            var uts = new List<double>();
            var rng = new UnitRandom(17UL);
            for (int i = 0; i < 300; i++) uts.Add(e.BirthUt + rng.Uniform(0.0, e.LifeSeconds));
            uts.Add(e.BirthUt);
            uts.Add(e.BirthUt + e.LifeSeconds);
            foreach (double ut in uts)
            {
                TrackState a, b;
                Assert.IsTrue(warm.TryTrack(e, ut, out a));
                Assert.IsTrue(new AdvectTracks(w, Kerbin).TryTrack(e, ut, out b), "cold");
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(a.Position.X), BitConverter.DoubleToInt64Bits(b.Position.X));
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(a.Position.Y), BitConverter.DoubleToInt64Bits(b.Position.Y));
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(a.Position.Z), BitConverter.DoubleToInt64Bits(b.Position.Z));
            }
            // the definition written out: steps at t_birth + k 300 s, then the partial step
            double q = e.BirthUt + 4321.5;
            Vec3d p = e.BirthAnchor;
            int k = 0;
            for (; e.BirthUt + (k + 1) * 300.0 <= q; k++) p = Trajectory.Step(w, Kerbin, p, e.BirthUt + k * 300.0, 300.0);
            p = Trajectory.Step(w, Kerbin, p, e.BirthUt + k * 300.0, q - (e.BirthUt + k * 300.0));
            TrackState s;
            Assert.IsTrue(warm.TryTrack(e, q, out s));
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(p.X), BitConverter.DoubleToInt64Bits(s.Position.X));
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(p.Z), BitConverter.DoubleToInt64Bits(s.Position.Z));
            Assert.IsFalse(warm.TryTrack(e, e.BirthUt - 1.0, out s), "not born");
            Assert.IsFalse(warm.TryTrack(e, e.BirthUt + e.LifeSeconds + 1.0, out s), "dead");
            Assert.IsFalse(warm.TryTrack(e, double.NaN, out s), "NaN");
        }

        [TestMethod]
        public void ATrackFollowsAUniformWindAndCarriesItsFrameAngle()
        {
            var w = new UniformBandWind(7.0, 0.0, Kerbin);
            var e = new WeatherEntity { Id = 9, BirthUt = 5000.0, LifeSeconds = 151200.0, BirthAnchor = Sphere.FromLatLon(0.0, 0.0), AngularRate = 1e-4, RadiusM = 2e5 };
            var t = new AdvectTracks(w, Kerbin);
            TrackState s;
            Assert.IsTrue(t.TryTrack(e, 5000.0 + 1000.0, out s));
            Vec3d expect = Sphere.FromLatLon(0.0, 7000.0 / Kerbin * 180.0 / Math.PI);
            Assert.IsTrue(Sphere.Distance(s.Position, expect, Kerbin) < 1e-3, "7 km east on the equator");
            Assert.AreEqual(7.0, s.EastMs, 0.0);
            Assert.AreEqual(0.1, s.FrameAngle, 1e-15);
        }

        // ---------------------------------------------------------------- camera-point mode and time in double

        [TestMethod]
        public void TheCameraPointDisplacementMatchesTheMapAndAUniformWind()
        {
            var band = new UniformBandWind(0.0, 5.0, Kerbin);
            var a = new Advect(1UL, 1, Kerbin, band, band, band);
            AdvectPhase f0, f1;
            a.Phases(AdvectGroup.F8, 1e9 + 30.0, RateClass.R0, 1.0, out f0, out f1);
            Vec3d cam = Sphere.FromLatLon(-0.1, -74.6);
            double de, dn;
            a.CameraPoint(f0, cam, 1e9 + 30.0, out de, out dn);
            Assert.AreEqual(5.0 * (1e9 + 30.0 - f0.Start), dn, 1e-3, "G-F8: D = u (UT - t_p)");
            Assert.AreEqual(0.0, de, 1e-3);
            // D_cam of a map group equals the map's displacement at the camera (two modes, one definition)
            var b = NewAdvect(() => new TestWind(Kerbin));
            double ut = 777777.0;
            AdvectPhase c0, c1;
            b.Phases(AdvectGroup.Cu, ut, RateClass.R0, 1.0, out c0, out c1);
            foreach (AdvectPhase p in new[] { c0, c1 })
            {
                double ce, cn, me, mn;
                InverseStats st;
                b.CameraPoint(p, cam, ut, out ce, out cn);
                b.Map(p).Displacement(cam, ut, null, out me, out mn, out st);
                Console.WriteLine("phase " + p.Index + ": camera point (" + ce.ToString("0.000") + ", " + cn.ToString("0.000") + ") m, map (" + me.ToString("0.000") + ", " + mn.ToString("0.000") + ") m");
                Assert.AreEqual(ce, me, LatticeBarM, "east, phase " + p.Index);
                Assert.AreEqual(cn, mn, LatticeBarM, "north, phase " + p.Index);
            }
        }

        // ---------------------------------------------------------------- P16-CHECK fixes

        // F1: a system that dies inside a phase fades its rigid frame out (AdvectTracks.DeathFade, the last 0.5 T_eff of its life) instead
        // of dropping it from one frame to the next; the displacement inside its inner radius is continuous across the death time.
        [TestMethod]
        public void ARigidFrameFadesOutBeforeItsSystemDiesInsideAPhase()
        {
            var a = NewAdvect(() => new TestWind(Kerbin));
            AdvectPhase p0, p1;
            a.Phases(AdvectGroup.Cu, 3600.0 * 1000 + 100.0, RateClass.R0, 1.0, out p0, out p1);
            double death = p0.Start + 2000.0;
            var sys = new WeatherEntity
            {
                Id = 77, BirthUt = p0.Start - 50000.0, LifeSeconds = death - (p0.Start - 50000.0),
                BirthAnchor = Sphere.FromLatLon(20.0, 40.0), AngularRate = 2.0 * Math.PI / 40000.0, RadiusM = 300000.0,
            };
            var systems = new List<WeatherEntity> { sys };
            AdvectMap map = a.Map(p0);
            TrackState c;
            Assert.IsTrue(a.Tracks.TryTrack(sys, death - 60.0, out c));
            Vec3d x = Sphere.Move(c.Position, Sphere.North(c.Position), 50000.0, Kerbin);
            double maxStep = 0.0, pe = double.NaN, pn = double.NaN;
            for (double ut = death - 60.0; ut <= death + 60.0; ut += 1.0)
            {
                double de, dn;
                InverseStats st;
                map.Displacement(x, ut, a.Frames(systems, p0, ut), out de, out dn, out st);
                Assert.IsTrue(st.Converged);
                if (!double.IsNaN(pe)) maxStep = Math.Max(maxStep, Math.Sqrt((de - pe) * (de - pe) + (dn - pn) * (dn - pn)));
                pe = de;
                pn = dn;
            }
            // the jump the fade removes: full rigid weight just before death against the Lagrangian map just after
            List<RigidFrame> before = a.Frames(systems, p0, death - 0.5);
            Assert.AreEqual(1, before.Count);
            Assert.IsTrue(AdvectMap.RigidWeight(before[0], x, Kerbin) < 1e-6, "the weight has faded to ~0 before death");
            RigidFrame unfaded = before[0];
            unfaded.FadeOut = 0.0;
            double ue, un, le, ln;
            InverseStats s1, s2;
            map.Displacement(x, death - 0.5, new List<RigidFrame> { unfaded }, out ue, out un, out s1);
            map.Displacement(x, death + 0.5, null, out le, out ln, out s2);
            double avoided = Math.Sqrt((ue - le) * (ue - le) + (un - ln) * (un - ln));
            Console.WriteLine("death inside a phase: largest 1 s change of D " + maxStep.ToString("0.000") + " m; jump without the fade " + avoided.ToString("0") + " m");
            Assert.IsTrue(avoided > 1000.0, "the test point sits where a frame drop would jump");
            Assert.IsTrue(maxStep < 100.0, "D is continuous across the death (largest 1 s change " + maxStep + " m)");
            // before the fade window the frame has its full weight
            Assert.AreEqual(0.0, AdvectTracks.DeathFade(sys, p0.Length, death - 0.5 * p0.Length - 1.0));
            Assert.AreEqual(1.0, AdvectTracks.DeathFade(sys, p0.Length, death));
            Assert.AreEqual(0, a.Frames(systems, p0, death + 1.0).Count, "no frame after death");
        }

        // F2: the track memo is keyed by the full track definition; an Id reused with another birth or anchor gets its own track.
        [TestMethod]
        public void TheTrackMemoIsKeyedByTheWholeTrackNotTheIdOnly()
        {
            var w = new TestWind(Kerbin);
            var t = new AdvectTracks(w, Kerbin);
            var e1 = new WeatherEntity { Id = 5, BirthUt = 1000.0, LifeSeconds = 151200.0, BirthAnchor = Sphere.FromLatLon(10.0, 20.0) };
            var e2 = e1;
            e2.BirthUt = 1300.0;
            var e3 = e1;
            e3.BirthAnchor = Sphere.FromLatLon(-30.0, 100.0);
            double ut = 50000.0;
            TrackState s1, s2, s3, c2, c3;
            Assert.IsTrue(t.TryTrack(e1, ut, out s1));
            Assert.IsTrue(t.TryTrack(e2, ut, out s2));
            Assert.IsTrue(t.TryTrack(e3, ut, out s3));
            Assert.IsTrue(new AdvectTracks(w, Kerbin).TryTrack(e2, ut, out c2));
            Assert.IsTrue(new AdvectTracks(w, Kerbin).TryTrack(e3, ut, out c3));
            Assert.AreEqual(3, t.MemoEntities, "three tracks, three memo entries");
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(c2.Position.X), BitConverter.DoubleToInt64Bits(s2.Position.X), "another birth: its own track");
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(c3.Position.Y), BitConverter.DoubleToInt64Bits(s3.Position.Y), "another anchor: its own track");
            Assert.IsTrue(Sphere.Distance(s1.Position, s2.Position, Kerbin) > 1.0);
            t.Forget(e2);
            Assert.AreEqual(2, t.MemoEntities);
        }

        // F4: track mode keeps the fixed 300 s grid aligned to birth and applies the general substep rule inside each step.
        [TestMethod]
        public void TrackModeAppliesTheGradientSubstepRuleInsideEachFixedStep()
        {
            var steep = new SolidBodyWind(0.001 * Kerbin, Kerbin); // |grad u| 1e-3 1/s -> h <= 100 s
            var t = new AdvectTracks(steep, Kerbin);
            Assert.AreEqual(3, t.SubstepsPerStep);
            Assert.AreEqual(1, new AdvectTracks(new TestWind(Kerbin), Kerbin).SubstepsPerStep, "the skeleton-like wind keeps one 300 s step");
            var e = new WeatherEntity { Id = 1, BirthUt = 1e9, LifeSeconds = 151200.0, BirthAnchor = Sphere.FromLatLon(35.0, 0.0) };
            double ut = e.BirthUt + 1000.0;
            Vec3d p = e.BirthAnchor;
            for (int k = 0; k < 3; k++) p = Trajectory.IntegrateAges(steep, Kerbin, p, e.BirthUt, k * 300.0, (k + 1) * 300.0, 3);
            p = Trajectory.IntegrateAges(steep, Kerbin, p, e.BirthUt, 900.0, 1000.0, 1);
            TrackState s;
            Assert.IsTrue(t.TryTrack(e, ut, out s));
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(p.X), BitConverter.DoubleToInt64Bits(s.Position.X));
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(p.Z), BitConverter.DoubleToInt64Bits(s.Position.Z));
        }

        // F8: a lookup that does not converge says so (Converged false, the residual of the returned last iterate); no silent fallback.
        [TestMethod]
        public void ANonConvergedInverseIsReportedToTheCaller()
        {
            var w = new TestWind(Kerbin);
            AdvectPhase p = AdvectPhase.At(AdvectGroup.Cu, 0, 3600.0 * 50 + 100.0, 0);
            var map = new AdvectMap(w, Kerbin, p);
            Vec3d x = Sphere.FromLatLon(25.0, 60.0);
            double ut = p.Start + 3000.0;
            InverseStats cut, full;
            Vec3d g = map.Inverse(x, ut, null, out cut, 0);
            Assert.IsFalse(cut.Converged, "no Newton step: the first-order guess misses by " + cut.ResidualM + " m");
            Assert.AreEqual(0, cut.Iterations);
            Assert.IsTrue(cut.ResidualM > AdvectMap.NewtonToleranceM);
            Assert.AreEqual(cut.ResidualM, Sphere.Distance(map.Forward(g, ut), x, Kerbin), 1e-6, "the residual is that of the returned point");
            map.Inverse(x, ut, null, out full);
            Assert.IsTrue(full.Converged && full.ResidualM <= AdvectMap.NewtonToleranceM);
        }

        // P10-v4 WP8 "lint against _Time / raw UT / UT x wind in cloud shaders" and 2.5 "No raw UT, no UT x wind on the GPU": the S0 field
        // march (ReDefinitionAtmospheresFieldMarch.compute and every file it includes) reads no engine time, no UT and no wind; comments are
        // stripped first. The old layer pass's shaders are not the S0 path (parked, removal P4 WP11) and are not linted here.
        [TestMethod]
        public void TheFieldMarchShadersReadNoEngineTimeNoUtAndNoWind()
        {
            string dir = System.IO.Path.Combine(RepoRoot.Root("src", "ReDefinition.csproj"), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders");
            var todo = new Stack<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            todo.Push("ReDefinitionAtmospheresFieldMarch.compute");
            var forbidden = new System.Text.RegularExpressions.Regex(@"\b(_Time|_SinTime|_CosTime|unity_DeltaTime|UT)\b|\b\w*Ut\b|\b\w*Wind\b");
            var include = new System.Text.RegularExpressions.Regex("#include\\s+\"([^\"]+)\"");
            var findings = new List<string>();
            while (todo.Count > 0)
            {
                string name = todo.Pop();
                if (!seen.Add(name)) continue;
                string path = System.IO.Path.Combine(dir, name);
                if (!System.IO.File.Exists(path)) continue; // engine includes (UnityCG.cginc) are not ours
                string text = System.IO.File.ReadAllText(path);
                text = System.Text.RegularExpressions.Regex.Replace(text, @"/\*.*?\*/", " ", System.Text.RegularExpressions.RegexOptions.Singleline);
                text = System.Text.RegularExpressions.Regex.Replace(text, @"//[^\n]*", " ");
                foreach (System.Text.RegularExpressions.Match m in include.Matches(text)) todo.Push(m.Groups[1].Value);
                foreach (System.Text.RegularExpressions.Match m in forbidden.Matches(text)) findings.Add(name + ": " + m.Value);
            }
            Console.WriteLine("linted " + seen.Count + " files: " + string.Join(", ", seen));
            Assert.IsTrue(seen.Count >= 5, "the include closure was found");
            Assert.AreEqual(0, findings.Count, string.Join("; ", findings));
        }

        [TestMethod]
        public void TheSamePhaseAgeAtUt1e9GivesTheSameBitsAsNearZero()
        {
            // time in double: with a time-independent wind, a phase of the same age at UT ~1e9 s and near 0 does the same operations
            var band = UniformBandWind.Toward(7.0, 70.0, Kerbin);
            var a = new Advect(3UL, 1, Kerbin, band, band, band);
            const double age = 1234.5;
            double lowUt = 3600.0 * 3 + age, highUt = 3600.0 * 277777 + age;
            Assert.IsTrue(highUt > 1e9 - 3600.0);
            AdvectPhase l0, l1, h0, h1;
            a.Phases(AdvectGroup.Cu, lowUt, RateClass.R0, 1.0, out l0, out l1);
            a.Phases(AdvectGroup.Cu, highUt, RateClass.R0, 1.0, out h0, out h1);
            Assert.AreEqual(l0.Weight, h0.Weight, 0.0);
            Assert.AreEqual(l1.Weight, h1.Weight, 0.0);
            Vec3d cam = Sphere.FromLatLon(-0.1, -74.6);
            double le, ln, he, hn;
            a.CameraPoint(l0, cam, lowUt, out le, out ln);
            a.CameraPoint(h0, cam, highUt, out he, out hn);
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(le), BitConverter.DoubleToInt64Bits(he));
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(ln), BitConverter.DoubleToInt64Bits(hn));
            InverseStats sl, sh;
            double me, mn, ne, nn;
            a.Map(l0).Displacement(cam, lowUt, null, out me, out mn, out sl);
            a.Map(h0).Displacement(cam, highUt, null, out ne, out nn, out sh);
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(me), BitConverter.DoubleToInt64Bits(ne));
            Assert.AreEqual(BitConverter.DoubleToInt64Bits(mn), BitConverter.DoubleToInt64Bits(nn));
        }
    }
}
