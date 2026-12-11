using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Tests.Atmospheres.AdvectionTests;
using ReDefinition.Tests.Atmospheres.BodyParameters;

namespace ReDefinition.Tests.Atmospheres.SkeletonTests
{
    // inside the namespace: a referenced game assembly has a global-namespace Trajectory
    using ReDefinition.Atmospheres.Advection;

    // S0 P18 SKELETON (S0-PLAN P18: "Out: belts; catalogue by counter-based hashes: LC1/LC2 with stages, anticyclones, TC (Holland + bands),
    // MCS/squall; tracks; w terms. Done: purity via P16's harness; ~60 systems at a UT; cyclones per hemisphere 4-9 (informative, P2 T6)").
    // Work order: PRE-P18-OLD-WEATHER-CHECK.md section 6 steps 1-6. Kerbin with the home raster (P11's 1 deg dump at L0), s_v 3.5 (product).
    [TestClass]
    public class P18SkeletonTests
    {
        private const double KerbinRadius = 600000.0, KerbinSiderealDay = 21549.425, KerbinYear = 9203544.6;
        private const ulong Seed = 0x5EEDUL;

        private static ScaleSheet sheet;
        private static TerrainRaster raster;

        private static ScaleSheet Sheet()
        {
            return sheet ?? (sheet = ScaleSheet.ForHomeBody(KerbinRadius, KerbinSiderealDay, true, true, 101.325, ScaleSheet.ProductVariant));
        }

        private static TerrainRaster Raster()
        {
            if (raster != null) return raster;
            TerrainRaster r = P11TerrainRasterTests.HomeRaster();
            r.Derive(Sheet());
            return raster = r;
        }

        private static SkeletonBody Kerbin(ulong seed = Seed)
        {
            return new SkeletonBody(Sheet(), KerbinRadius, 0.0, KerbinYear, seed, Raster());
        }

        private static Skeleton NewSkeleton(Func<ISteeringWind, ISteeringWind> trackWind = null)
        {
            return new Skeleton(Kerbin(), 1, trackWind);
        }

        // UTs spread over 240 Kerbin days (P2 R17's climatology span), random (purity makes random UTs legal)
        private static double[] SpreadUts(int n, ulong salt)
        {
            var rng = new UnitRandom(salt);
            var u = new double[n];
            for (int i = 0; i < n; i++) u[i] = Math.Floor(rng.Next() * 240.0 * KerbinSiderealDay / 600.0) * 600.0 + 1e7;
            return u;
        }

        private static readonly double[] ProbeLat = { 0.08, 0.85, -0.9, 0.35 };
        private static readonly double[] ProbeLon = { -1.3, 0.4, 2.2, -2.8 };

        private static void Add(List<ulong> o, double v) { o.Add((ulong)BitConverter.DoubleToInt64Bits(v)); }

        // everything P18 gives at a UT: the list (id, kind, parent, birth, life, anchor, position, age, window) and the fields at four probes
        // plus at every system centre (winds at four heights, w at three, pressure, Ekman, orography)
        private static ulong[] EvaluateSkeleton(Skeleton sk, int index, double ut)
        {
            var o = new List<ulong>();
            SkeletonSnapshot s = sk.At(ut);
            var sample = new SkeletonSample();
            var lats = new List<double>(ProbeLat);
            var lons = new List<double>(ProbeLon);
            foreach (SkeletonSystem y in s.Systems)
            {
                o.Add((ulong)y.Id);
                o.Add((ulong)y.Kind);
                o.Add((ulong)y.ParentId);
                Add(o, y.Entity.BirthUt);
                Add(o, y.Entity.LifeSeconds);
                Add(o, y.Position.X);
                Add(o, y.Position.Y);
                Add(o, y.Position.Z);
                Add(o, y.Age);
                Add(o, y.Window);
                if (index % 5 == 0)
                {
                    lats.Add(y.LatRad + 0.01);
                    lons.Add(y.LonRad - 0.01);
                }
            }
            for (int k = 0; k < lats.Count; k++)
            {
                sk.Sample(s, lats[k], lons[k], sample);
                for (int l = 0; l < 4; l++)
                {
                    Add(o, sample.WindE[l]);
                    Add(o, sample.WindN[l]);
                }
                for (int l = 0; l < 3; l++) Add(o, sample.W[l]);
                Add(o, sample.PressurePa);
                Add(o, sample.WEkman);
                Add(o, sample.WOrographic);
            }
            return o.ToArray();
        }

        // ---------------------------------------------------------------- Done 1: purity via P16's harness

        [TestMethod]
        public void A1TheSkeletonIsBitwiseEqualOverTenThousandRandomOrderLatticeUts()
        {
            double[] uts = P16AdvectTests.LatticeUts(10000);
            Assert.IsTrue(uts.Contains(0.0) && uts.Contains(1e6) && uts.Contains(1e9));
            P16AdvectTests.PurityResult r = P16AdvectTests.RunPurity(() => NewSkeleton(), EvaluateSkeleton, uts, 0x18A1UL);
            Console.WriteLine("P18 A1: " + r.Uts + " UTs, " + r.Values + " values compared bitwise, mismatched UTs " + r.MismatchedUts + ", values " +
                              r.MismatchedValues + "; sequential " + r.SequentialMs.ToString("0") + " ms, random order " + r.RandomMs.ToString("0") + " ms");
            Assert.IsTrue(r.Values > 10000L * 100L, "every UT gave its outputs (" + r.Values + ")");
            Assert.AreEqual(0, r.MismatchedUts, "first mismatch at UT " + r.FirstMismatchUt.ToString("R"));
        }

        // the injected static counter (P10-v4 T1a): a hidden state in the wind the tracks integrate
        private sealed class CounterWind : ISteeringWind
        {
            internal static long Calls;
            private readonly ISteeringWind inner;
            internal CounterWind(ISteeringWind inner) { this.inner = inner; }

            public void Velocity(Vec3d p, double ut, out double eastMs, out double northMs)
            {
                inner.Velocity(p, ut, out eastMs, out northMs);
                Calls++;
                eastMs += 1e-6 * (Calls % 1024);
            }

            public double GradientBound { get { return inner.GradientBound; } }
        }

        [TestMethod]
        public void A1TheInjectedStaticCounterIsCaught()
        {
            double[] uts = P16AdvectTests.LatticeUts(10000).Where((u, i) => i % 10 == 0).ToArray();
            CounterWind.Calls = 0;
            P16AdvectTests.PurityResult r = P16AdvectTests.RunPurity(() => NewSkeleton(w => new CounterWind(w)), EvaluateSkeleton, uts, 0x18A1UL);
            Console.WriteLine("P18 A1 injected counter: " + r.Uts + " UTs, mismatched UTs " + r.MismatchedUts + ", values " + r.MismatchedValues + " of " + r.Values);
            Assert.IsTrue(r.MismatchedUts > 0, "the harness reports the injected counter");
        }

        // A1: no mutable static state and no ThreadStatic in the skeleton's types (PRE-P18 section 4)
        [TestMethod]
        public void TheSkeletonHoldsNoMutableStaticAndNoThreadStatic()
        {
            Type[] types = typeof(Skeleton).Assembly.GetTypes().Where(t => t.Namespace == "ReDefinition.Atmospheres.Skeleton").ToArray();
            Assert.IsTrue(types.Length >= 8, "skeleton types found: " + types.Length);
            var bad = new List<string>();
            foreach (Type t in types)
            {
                foreach (FieldInfo f in t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (f.IsLiteral) continue;
                    if (f.GetCustomAttributes(typeof(ThreadStaticAttribute), false).Length > 0) bad.Add(t.Name + "." + f.Name + " (ThreadStatic)");
                    else if (!f.IsInitOnly) bad.Add(t.Name + "." + f.Name + " (mutable static)");
                    else if (f.FieldType.IsArray) bad.Add(t.Name + "." + f.Name + " (static array)");
                }
            }
            Assert.AreEqual(0, bad.Count, string.Join(", ", bad));
        }

        // ---------------------------------------------------------------- Done 2 and 3: the count at a UT and cyclones per hemisphere

        [TestMethod]
        public void TheCatalogueHoldsAboutSixtySystemsAndFourToNineCyclonesPerHemisphere()
        {
            Skeleton sk = NewSkeleton();
            double[] uts = SpreadUts(240, 0x60UL);
            var counts = new List<int>();
            var cycN = new List<int>();
            var cycS = new List<int>();
            var kinds = new Dictionary<SystemKind, double>();
            foreach (SystemKind k in Enum.GetValues(typeof(SystemKind))) kinds[k] = 0.0;
            var sw = Stopwatch.StartNew();
            foreach (double ut in uts)
            {
                SkeletonSnapshot s = sk.At(ut);
                counts.Add(s.Systems.Count);
                cycN.Add(s.Cyclones(1, 0.05));
                cycS.Add(s.Cyclones(-1, 0.05));
                foreach (SkeletonSystem y in s.Systems) kinds[y.Kind] += 1.0 / uts.Length;
            }
            double buildMs = sw.Elapsed.TotalMilliseconds / uts.Length;
            Func<List<int>, string> stats = l => "mean " + l.Average().ToString("0.00") + ", min " + l.Min() + ", max " + l.Max() + ", median " +
                                                 l.OrderBy(v => v).ElementAt(l.Count / 2);
            double inN = cycN.Count(v => v >= 4 && v <= 9) / (double)cycN.Count, inS = cycS.Count(v => v >= 4 && v <= 9) / (double)cycS.Count;
            Console.WriteLine("systems per UT (240 UTs over 240 Kerbin days): " + stats(counts));
            Console.WriteLine("cyclones north (window > 0.05): " + stats(cycN) + "; share of UTs in 4-9: " + inN.ToString("0.00"));
            Console.WriteLine("cyclones south (window > 0.05): " + stats(cycS) + "; share of UTs in 4-9: " + inS.ToString("0.00"));
            Console.WriteLine("mean per kind: " + string.Join(", ", kinds.Select(kv => kv.Key + " " + kv.Value.ToString("0.00"))));
            Console.WriteLine("catalogue build: " + buildMs.ToString("0.00") + " ms per UT (CPU, cold tracks mostly)");
            // ~60 (P2 4.0 "~60 systems on Kerbin (verify in T6)"): the bar is Claude's, +-25 %
            Assert.IsTrue(counts.Average() >= 45.0 && counts.Average() <= 75.0, "mean count " + counts.Average());
            // 4-9 per hemisphere (informative, P2 T6): the mean must lie inside
            Assert.IsTrue(cycN.Average() >= 4.0 && cycN.Average() <= 9.0, "north mean " + cycN.Average());
            Assert.IsTrue(cycS.Average() >= 4.0 && cycS.Average() <= 9.0, "south mean " + cycS.Average());
            foreach (SystemKind k in Enum.GetValues(typeof(SystemKind)))
                Assert.IsTrue(kinds[k] > 0.0, "kind " + k + " occurs");
        }

        // ---------------------------------------------------------------- record, belts, steering

        [TestMethod]
        public void TheBodyRecordFollowsTheScaleSheet()
        {
            SkeletonBody b = Kerbin();
            Console.WriteLine("s_h " + b.Sh.ToString("0.000") + ", s_v " + b.Sv + ", s_t " + b.St.ToString("0.0000") + "; MinWidth " + b.MinWidthM.ToString("0") +
                              " m (grid-L0 texel " + b.GridL0TexelM.ToString("0") + " m); speed factor " + b.SpeedFactor.ToString("0.0000"));
            Assert.AreEqual(10.6, b.Sh, 0.02);
            Assert.AreEqual(3.5, b.Sv, 1e-12);
            Assert.AreEqual(4.0, b.St, 0.01);
            // C6: three grid-L0 texels (face centre step), not the old 512 x 256 map's 22 km
            Assert.AreEqual(3.0 * 0.5 * Math.PI / 256.0 * KerbinRadius, b.MinWidthM, 1e-6);
            Assert.AreEqual(11045.0, b.MinWidthM, 1.0);
            // the subtropical highs' longitudes are fixed at construction, three per hemisphere, at least 2 pi / 4 apart
            Assert.AreEqual(6, b.HighLongitudes.Length);
            for (int h = 0; h < 2; h++)
                for (int i = 0; i < 3; i++)
                    for (int j = i + 1; j < 3; j++)
                        Assert.IsTrue(Math.Abs(AtmoSim.Core.DMath.WrapPi(b.HighLongitudes[3 * h + i] - b.HighLongitudes[3 * h + j])) >= 2.0 * Math.PI / 4.0 - 1e-9);
            Console.WriteLine("high longitudes (deg): " + string.Join(", ", b.HighLongitudes.Select(v => (v * 180.0 / Math.PI).ToString("0"))));
        }

        [TestMethod]
        public void TheSteeringIsRigidInTheStormTrackAndTradesInTheTropics()
        {
            SkeletonBody b = Kerbin();
            var st = new ClimatologicalSteering(b);
            double e, n;
            var rates = new List<double>();
            var drifts = new List<double>();
            foreach (double d in new[] { 33.0, 45.0, 55.0, 65.0, -40.0, -60.0 })
            {
                double lat = d * Math.PI / 180.0;
                st.AtLatitude(lat, out e, out n);
                rates.Add(e / (KerbinRadius * Math.Cos(lat)));
                drifts.Add(Math.Sign(d) * n);
            }
            Console.WriteLine("pattern rate " + st.PatternOmega.ToString("E4") + " rad/s (" + (st.PatternOmega * KerbinRadius * Math.Cos(48 * Math.PI / 180)).ToString("0.000") +
                              " m/s at 48 deg); poleward drift " + st.PoleDriftMs.ToString("0.000") + " m/s; |grad u| bound " + st.GradientBound.ToString("E3") + " 1/s");
            foreach (double r in rates) Assert.AreEqual(st.PatternOmega, r, 1e-15 + 1e-9 * st.PatternOmega, "one angular rate over the band");
            foreach (double v in drifts) Assert.AreEqual(st.PoleDriftMs, v, 1e-12, "one poleward drift over the band");
            // the storm-track steering 12 m/s reference -> x s_t / s_h; trades 7 m/s (P2 83: "trade 7 -> 2.6 m/s")
            Assert.AreEqual(12.0 * b.SpeedFactor, st.PatternOmega * KerbinRadius * Math.Cos(48 * Math.PI / 180), 1e-9);
            st.AtLatitude(0.1, out e, out n);
            Assert.AreEqual(-7.0 * b.SpeedFactor, e, 1e-9);
            Assert.AreEqual(2.64, -e, 0.02);
            // the substep rule gives one RK2 substep per 300 s (h <= 0.1 / bound)
            Assert.IsTrue(0.1 / st.GradientBound > 300.0, "0.1 / bound " + (0.1 / st.GradientBound));
        }

        [TestMethod]
        public void TheBeltsSitAtTheReferenceLatitudes()
        {
            SkeletonBody b = Kerbin();
            double belt, sub;
            var beltBy = new double[91];
            var subBy = new double[91];
            for (int d = 0; d <= 90; d++)
                for (int k = 0; k < 72; k++)
                {
                    Belts.At(b, d * Math.PI / 180.0, k * 5.0 * Math.PI / 180.0 - Math.PI, 3e7, out belt, out sub);
                    beltBy[d] += belt / 72.0;
                    subBy[d] += sub / 72.0;
                }
            int beltMax = Array.IndexOf(beltBy, beltBy.Max()), subMax = Array.IndexOf(subBy, subBy.Max());
            Console.WriteLine("zonal belt maximum at " + beltMax + " deg (" + beltBy[beltMax].ToString("0.00") + "), subtropical descent maximum at " + subMax + " deg (" +
                              subBy[subMax].ToString("0.00") + ")");
            Assert.IsTrue(beltMax <= 5, "ITCZ near the equator at equinox");
            Assert.IsTrue(subMax >= 25 && subMax <= 35, "subtropical descent ~30 deg");
        }

        // ---------------------------------------------------------------- catalogue: lives, tracks, children, kinds

        [TestMethod]
        public void LivesAreTheReferenceLivesOverSt()
        {
            Skeleton sk = NewSkeleton();
            double st = sk.Body.St;
            var life = new Dictionary<SystemKind, List<double>>();
            foreach (double ut in SpreadUts(60, 0x11FEUL))
                foreach (SkeletonSystem y in sk.At(ut).Systems)
                {
                    if (!y.Tracked) continue;
                    List<double> l;
                    if (!life.TryGetValue(y.Kind, out l)) life[y.Kind] = l = new List<double>();
                    l.Add(y.Entity.LifeSeconds);
                }
            foreach (var kv in life)
                Console.WriteLine(kv.Key + ": life " + (kv.Value.Min() / 3600.0).ToString("0.0") + "-" + (kv.Value.Max() / 3600.0).ToString("0.0") + " h");
            foreach (double v in life[SystemKind.CycloneLc1].Concat(life[SystemKind.CycloneLc2]))
                Assert.IsTrue(v >= 3.0 * 86400.0 / st - 1e-6 && v <= 7.0 * 86400.0 / st + 1e-6, "cyclone life 3-7 days / s_t (P2 85): " + v);
            foreach (double v in life[SystemKind.Mcs].Concat(life[SystemKind.SquallLine]))
                Assert.IsTrue(v >= 6.0 * 3600.0 / st - 1e-6 && v <= 18.0 * 3600.0 / st + 1e-6, "MCS life 6-18 h / s_t: " + v);
        }

        [TestMethod]
        public void EveryPositionIsItsAdvectTrackAndChildrenHaveTheirOwnAnchorAndParent()
        {
            Skeleton sk = NewSkeleton();
            int children = 0, tracked = 0;
            foreach (double ut in SpreadUts(40, 0xC41DUL))
            {
                SkeletonSnapshot s = sk.At(ut);
                var ids = new HashSet<long>(s.Systems.Select(y => y.Id));
                Assert.AreEqual(s.Systems.Count, ids.Count, "ids are unique at a UT");
                foreach (SkeletonSystem y in s.Systems)
                {
                    if (!y.Tracked) continue;
                    tracked++;
                    // a fresh Advect over the same steering gives the same bits (track mode from the birth anchor, P16)
                    var fresh = new AdvectTracks(sk.Catalogue.Steering, KerbinRadius);
                    TrackState t;
                    Assert.IsTrue(fresh.TryTrack(y.Entity, ut, out t));
                    Assert.AreEqual(t.Position.X, y.Position.X, 0.0);
                    Assert.AreEqual(t.Position.Y, y.Position.Y, 0.0);
                    Assert.AreEqual(t.Position.Z, y.Position.Z, 0.0);
                    if (y.Kind == SystemKind.PolarLow || y.Kind == SystemKind.SecondaryWave)
                    {
                        children++;
                        Assert.IsTrue(ids.Contains(y.ParentId), "the parent is in the list");
                        SkeletonSystem p = s.Systems.First(q => q.Id == y.ParentId);
                        Assert.IsTrue(y.Entity.BirthUt > p.Entity.BirthUt, "born after the parent");
                        Assert.IsTrue(Sphere.Distance(y.Entity.BirthAnchor, p.Entity.BirthAnchor, KerbinRadius) > 1000.0, "own anchor");
                    }
                }
            }
            Console.WriteLine("tracked systems checked " + tracked + ", children " + children);
            Assert.IsTrue(children > 0);
        }

        [TestMethod]
        public void Lc1AndLc2RunThroughTheirStages()
        {
            Skeleton sk = NewSkeleton();
            var stages = new Dictionary<string, int>();
            foreach (double ut in SpreadUts(120, 0x57A9UL))
            {
                SkeletonSnapshot s = sk.At(ut);
                foreach (SkeletonSystem y in s.Systems)
                {
                    if (y.Kind != SystemKind.CycloneLc1 && y.Kind != SystemKind.CycloneLc2) continue;
                    string key = y.Kind + "/" + y.Stage;
                    int c;
                    stages.TryGetValue(key, out c);
                    stages[key] = c + 1;
                }
            }
            Console.WriteLine(string.Join(", ", stages.OrderBy(kv => kv.Key).Select(kv => kv.Key + " " + kv.Value)));
            foreach (string k in new[] { "CycloneLc1/wave", "CycloneLc1/mature", "CycloneLc1/occluded", "CycloneLc1/decay", "CycloneLc2/wave", "CycloneLc2/fracture",
                         "CycloneLc2/bent-back", "CycloneLc2/seclusion", "CycloneLc2/decay" })
                Assert.IsTrue(stages.ContainsKey(k), "stage " + k + " occurs");
        }

        // ---------------------------------------------------------------- w terms and the PV-blob flow

        private static SkeletonSystem FirstOf(Skeleton sk, Func<SkeletonSystem, bool> pick, out SkeletonSnapshot snap)
        {
            foreach (double ut in SpreadUts(400, 0xF1A5UL))
            {
                SkeletonSnapshot s = sk.At(ut);
                SkeletonSystem y = s.Systems.FirstOrDefault(pick);
                if (y != null)
                {
                    snap = s;
                    return y;
                }
            }
            snap = null;
            return null;
        }

        [TestMethod]
        public void ACycloneLiftsItsHeadPumpsAtTheLowAndTurnsCyclonically()
        {
            Skeleton sk = NewSkeleton();
            SkeletonSnapshot s;
            SkeletonSystem y = FirstOf(sk, q => q.Kind == SystemKind.CycloneLc1 && q.Stage == "mature" && q.Window > 0.8 && q.Hs > 0, out s);
            Assert.IsNotNull(y);
            CycloneTemplate t = s.Templates[y.Template];
            double lat, lon;
            CycloneTemplates.FrameToLatLon(t, t.Cx, t.Cy, out lat, out lon);
            var o = new SkeletonSample();
            sk.Sample(s, lat, lon, o);
            Console.WriteLine("mature LC1 at the low: w " + string.Join(" / ", o.W.Select(v => v.ToString("0.0000"))) + " m/s (frontal " + o.WFrontal[1].ToString("0.0000") +
                              ", Ekman " + o.WEkman.ToString("0.0000") + "), p " + o.PressurePa.ToString("0") + " Pa");
            Assert.IsTrue(o.WFrontal[1] > 0.0, "head ascent");
            Assert.IsTrue(o.WEkman > 0.0, "Ekman pumping at a low");
            Assert.IsTrue(o.PressurePa < 0.0, "low pressure");
            // cyclonic (counter-clockwise in the north) circulation at the BL top: east of the low the balanced wind blows north
            double dLon = 0.6 * t.L / (KerbinRadius * Math.Cos(lat));
            var e = new SkeletonSample();
            var wv = new SkeletonSample();
            sk.Sample(s, lat, lon + dLon, e);
            sk.Sample(s, lat, lon - dLon, wv);
            double ce, cn;
            sk.ClimateWind(s, 1, lat, out ce, out cn);
            Console.WriteLine("north component minus climate: east of low " + (e.WindN[1] - cn).ToString("0.00") + ", west of low " + (wv.WindN[1] - cn).ToString("0.00") + " m/s");
            Assert.IsTrue(e.WindN[1] - cn > 0.0 && wv.WindN[1] - cn < 0.0, "cyclonic turning");
        }

        [TestMethod]
        public void HighsSubsideAndTheFullClassesCarryNoStampedHeadSpiral()
        {
            Skeleton sk = NewSkeleton();
            SkeletonSnapshot s = sk.At(3e7);
            SkeletonSystem high = s.Systems.First(q => q.Kind == SystemKind.SubtropicalHigh);
            var o = new SkeletonSample();
            sk.Sample(s, high.LatRad, high.LonRad, o);
            Console.WriteLine("subtropical high centre: w " + string.Join(" / ", o.W.Select(v => v.ToString("0.00000"))) + ", sub " + o.Sub.ToString("0.00"));
            Assert.IsTrue(o.W[1] < 0.0 && o.W[2] < 0.0, "subsidence");

            // the head: full classes radially smooth; warp tier the stamped log spiral (azimuthal contrast)
            SkeletonSystem y = FirstOf(sk, q => q.Kind == SystemKind.CycloneLc1 && q.Stage == "occluded" && q.Window > 0.5, out s);
            Assert.IsNotNull(y);
            CycloneTemplate t = s.Templates[y.Template];
            double full = 0.0, warp = 0.0;
            var fv = new List<double>();
            var wvv = new List<double>();
            for (int k = 0; k < 72; k++)
            {
                double a = k * Math.PI / 36.0, r = 0.5 * t.Rh;
                double lat, lon;
                CycloneTemplates.FrameToLatLon(t, t.Cx + r * Math.Cos(a), t.Cy + r * Math.Sin(a), out lat, out lon);
                var to = new TemplateOutput();
                to.Clear(0.0);
                CycloneTemplates.Evaluate(t, Math.Sin(lat), Math.Cos(lat), lat, lon, 0.09, 0.45, 0.82, false, ref to);
                fv.Add(to.AscentMid);
                to.Clear(0.0);
                CycloneTemplates.Evaluate(t, Math.Sin(lat), Math.Cos(lat), lat, lon, 0.09, 0.45, 0.82, true, ref to);
                wvv.Add(to.Descent - to.AscentMid);
            }
            full = fv.Max() - fv.Min();
            warp = wvv.Max() - wvv.Min();
            Console.WriteLine("ring at 0.5 Rh about the low: full-class ascent spread " + full.ToString("0.000") + ", warp-tier spread " + warp.ToString("0.000"));
            Assert.IsTrue(warp > full, "the stamped spiral exists only in the warp tier");
        }

        [TestMethod]
        public void ATropicalCycloneHasAHollandVortexAndItsBands()
        {
            Skeleton sk = NewSkeleton();
            SkeletonSnapshot s;
            SkeletonSystem y = FirstOf(sk, q => q.Kind == SystemKind.TropicalCyclone && q.Window > 0.7, out s);
            Assert.IsNotNull(y, "a mature TC within 400 UTs");
            TropicalCycloneState tc = y.Tc;
            // the radial profile: maximum at the RMW
            double best = 0.0, rBest = 0.0;
            for (double rn = 0.2; rn < 5.0; rn += 0.02)
            {
                double v = TropicalCyclones.HollandE(tc, rn * tc.RmwE);
                if (v > best) { best = v; rBest = rn; }
            }
            Console.WriteLine("TC: RMW " + (tc.RmwM / 1000.0).ToString("0.0") + " km body, deficit " + (tc.DeficitE * tc.W / 100.0).ToString("0") + " hPa, B " + tc.B.ToString("0.00") +
                              ", v_max " + best.ToString("0.0") + " m/s reference = " + sk.Body.BodySpeed(best).ToString("0.0") + " m/s body at " + rBest.ToString("0.00") + " RMW; bands " + tc.Bands);
            Assert.AreEqual(1.0, rBest, 0.1, "Holland maximum at the RMW");
            // P2 139: RMW 2.8-5.7 km Kerbin
            Assert.IsTrue(tc.RmwM >= 2700.0 && tc.RmwM <= 5800.0);
            // T7-like (informative): band maxima on a ring at 4 RMW
            var w = new List<double>();
            var o = new SkeletonSample();
            for (int k = 0; k < 360; k++)
            {
                double a = k * Math.PI / 180.0, d = 4.0 * tc.RmwM / KerbinRadius;
                double lat = y.LatRad + d * Math.Cos(a), lon = y.LonRad + d * Math.Sin(a) / Math.Cos(y.LatRad);
                sk.Sample(s, lat, lon, o);
                w.Add(o.WTc[0]);
            }
            int maxima = 0;
            double mean = w.Average();
            for (int k = 0; k < 360; k++)
                if (w[k] > w[(k + 359) % 360] && w[k] >= w[(k + 1) % 360] && w[k] > mean) maxima++;
            Console.WriteLine("band w maxima on the 4 RMW ring: " + maxima + " (bands " + tc.Bands + ")");
            Assert.IsTrue(maxima >= 1);
        }

        [TestMethod]
        public void OrographicLiftIsZeroOverSeaAndBoundedByTheSlope()
        {
            Skeleton sk = NewSkeleton();
            SkeletonSnapshot s = sk.At(5e7);
            var o = new SkeletonSample();
            var rng = new UnitRandom(0x0A0AUL);
            int land = 0, sea = 0;
            double wMax = 0.0, water = 0.0;
            for (int i = 0; i < 3000; i++)
            {
                double lat = Math.Asin(rng.Uniform(-1.0, 1.0)), lon = rng.Uniform(-Math.PI, Math.PI);
                sk.Sample(s, lat, lon, o);
                water += sk.Body.WaterAt(lat, lon) / 3000.0;
                double h = sk.Body.HEffAt(lat, lon);
                if (h <= 0.0)
                {
                    sea++;
                    Assert.AreEqual(0.0, o.WOrographic, "no lift over sea");
                    continue;
                }
                land++;
                double u = Math.Sqrt(o.WindE[1] * o.WindE[1] + o.WindN[1] * o.WindN[1]);
                // |w| <= |U| |grad h| with |grad h| bounded by the raster's step over two texels: h_max / (2 texels) generously
                Assert.IsTrue(Math.Abs(o.WOrographic) <= u * 2000.0 / sk.Body.GridL0TexelM + 1e-9, "bounded");
                wMax = Math.Max(wMax, Math.Abs(o.WOrographic));
            }
            Console.WriteLine("orography: points with h_eff > 0 " + land + ", h_eff <= 0 " + sea + " (mean water share " + water.ToString("0.000") + "), largest |w_oro| " + wMax.ToString("0.0000") + " m/s");
            Assert.IsTrue(land > 100 && wMax > 0.0);
        }

        [TestMethod]
        public void TheWindBetweenTheHeightsIsP17sProfile()
        {
            Skeleton sk = NewSkeleton();
            SkeletonSnapshot s = sk.At(2e7);
            var o = new SkeletonSample();
            sk.Sample(s, 0.8, 0.3, o);
            for (int k = 0; k < 4; k++)
            {
                double e, n;
                sk.WindAt(o, sk.Body.WindHeightsM[k] * (1.0 + 1e-9), 1.0, out e, out n);
                Assert.AreEqual(o.WindE[k], e, 1e-6 + 1e-6 * Math.Abs(o.WindE[k]));
                Assert.AreEqual(o.WindN[k], n, 1e-6 + 1e-6 * Math.Abs(o.WindN[k]));
            }
            Console.WriteLine("winds at the four heights (m/s east): " + string.Join(" / ", o.WindE.Select(v => v.ToString("0.00"))));
        }

        // the cost row (information, P2 143 / PRE-P18 step 6): CPU per point and systems in reach
        [TestMethod]
        public void TheCostPerPointIsReported()
        {
            Skeleton sk = NewSkeleton();
            SkeletonSnapshot s = sk.At(4e7);
            var o = new SkeletonSample();
            var rng = new UnitRandom(0xC057UL);
            int n = 20000;
            long reach = 0;
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < n; i++)
            {
                sk.Sample(s, Math.Asin(rng.Uniform(-1.0, 1.0)), rng.Uniform(-Math.PI, Math.PI), o);
                reach += o.SystemsInReach;
            }
            double us = sw.Elapsed.TotalMilliseconds * 1000.0 / n;
            Console.WriteLine("Sample: " + us.ToString("0.0") + " us per point (CPU, Release), systems in reach per point " + (reach / (double)n).ToString("0.00") + " of " + s.Systems.Count);
            Assert.IsTrue(us > 0.0);
        }
    }
}
