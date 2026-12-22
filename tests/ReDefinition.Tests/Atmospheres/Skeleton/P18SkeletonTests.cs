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
            // the storm-track steering = the body's level-2 climatological westerly at the jet latitude (GENERATOR-DESIGN 5.1 (E')) -> x s_t / s_h.
            // PIN RENEWED (D-GF-123, wind-table): the level-2 row is the sourced NCEP R1 1991-2020 annual zonal mean (ClimateWindSource) at the
            // column's 3 km pressure (this skeleton-only body: the standard column, ~701 hPa) near its 700 hPa maximum (11.45 at 47.5 deg,
            // 11.34 at 50), no longer 7 x 1.0 + 30 x 0.4 = 19 from the [CLAUDE] level factors. Trades 7 m/s (P2 83: "trade 7 -> 2.6 m/s").
            double steer = b.StormSteerE;
            Assert.AreEqual(2, DynamicsReferenceTable.StormSteerLevel, "the steering level is wind level 2 (3 km reference, ~700 hPa)");
            Console.WriteLine("level-2 westerly at the jet latitude " + steer.ToString("0.0000") + " m/s ref; 3 km column pressure "
                              + b.Wind.PressureRow(19, 2).ToString("0.0") + " hPa");
            Assert.AreEqual(11.3957, steer, 1e-3, "level-2 westerly at the jet latitude");
            Assert.AreEqual(steer * b.SpeedFactor, st.PatternOmega * KerbinRadius * Math.Cos(48 * Math.PI / 180), 1e-9);
            st.AtLatitude(0.1, out e, out n);
            Assert.AreEqual(-7.0 * b.SpeedFactor, e, 1e-9);
            Assert.AreEqual(2.64, -e, 0.02);
            // the substep rule gives one RK2 substep per 300 s (h <= 0.1 / bound)
            Assert.IsTrue(0.1 / st.GradientBound > 300.0, "0.1 / bound " + (0.1 / st.GradientBound));
        }

        // D-GF-123: the climatological wind rows are the sourced NCEP R1 1991-2020 annual zonal mean (ClimateWindSource), read at the 10 m
        // row (level 0) and at the column's pressure of the 1 / 3 / 9 km reference heights (levels 1-3), the latitude axis tied to the jet;
        // the float twin reads the same rows by the same rule
        [TestMethod]
        public void TheClimateWindIsTheSourcedZonalMeanAtTheColumnsPressures()
        {
            DynamicsReferenceTable T = DynamicsReferenceTable.Earth;
            WindClimatology w = T.Wind;
            // the source's own rows (two-hemisphere annual means, m/s) at 45 deg: 10 m, 850, 700, 300 hPa
            double e, p;
            w.At10m(45.0, out e, out p);
            Assert.AreEqual(3.65, e, 1e-9);
            w.AtPressure(45.0, 850.0, out e, out p);
            Assert.AreEqual(8.04, e, 1e-9);
            w.AtPressure(45.0, 700.0, out e, out p);
            Assert.AreEqual(11.22, e, 1e-9);
            w.AtPressure(45.0, 300.0, out e, out p);
            Assert.AreEqual(22.88, e, 1e-9);
            // ln p between the levels: 775 hPa between 850 and 700
            w.AtPressure(45.0, 775.0, out e, out p);
            double g = Math.Log(775.0 / 850.0) / Math.Log(700.0 / 850.0);
            Assert.AreEqual(8.04 + (11.22 - 8.04) * g, e, 1e-9);
            // the source jet: the 700 hPa maximum's parabola vertex (11.22 / 11.45 / 11.34 at 45 / 47.5 / 50)
            Assert.AreEqual(47.5 + 2.5 * 0.5 * (11.22 - 11.34) / (11.22 - 2.0 * 11.45 + 11.34), w.JetLatDeg, 1e-9);
            Assert.AreEqual(47.94, w.JetLatDeg, 0.01);
            // no extrapolation outside the rows
            Assert.ThrowsException<ArgumentOutOfRangeException>(() => w.AtPressure(45.0, 150.0, out e, out p));

            SkeletonBody b = Kerbin();
            ClimateWindRows r = b.Wind;
            var lines = new List<string>();
            foreach (int k in new[] { 0, 1, 2, 3 })
            {
                string line = "level " + k + ":";
                foreach (double d in new[] { 15.0, 30.0, 45.0, 60.0 })
                {
                    r.At(k, d, T.JetLatDeg, T.JetLatDeg, out e, out p);
                    line += " " + d.ToString("0") + " deg " + e.ToString("0.00") + " / " + p.ToString("0.00");
                }
                lines.Add(line + " (column " + r.PressureRow(18, k).ToString("0") + " hPa at 45 deg)");
            }
            foreach (string l in lines) Console.WriteLine(l);
            // level 0 is the 10 m row on the jet-tied axis (45 deg body -> 44.94 deg source)
            double s45 = ClimateWindRows.JetAxis(45.0, T.JetLatDeg, w.JetLatDeg);
            w.At10m(s45, out e, out p);
            Assert.AreEqual(e, r.EastRow(18, 0), 1e-12);
            Assert.AreEqual(p, r.PoleRow(18, 0), 1e-12);
            // levels 1-3: the standard column's (no body column) pressure at 1 / 3 / 9 km reference
            var std = ReDefinition.Atmospheres.BodyParameters.ReferenceColumn.ForSurfaceTemperature(ClimateWindRows.StandardSeaLevelK);
            for (int k = 1; k < 4; k++)
            {
                double pk = std.PressureHpa(ReDefinition.Atmospheres.WeatherState.I1Layout.WindHeightsRefM[k]);
                Assert.AreEqual(pk, r.PressureRow(18, k), 1e-9);
                w.AtPressure(s45, pk, out e, out p);
                Assert.AreEqual(e, r.EastRow(18, k), 1e-12, "level " + k);
            }
            Assert.IsTrue(r.PressureRow(18, 1) > 850.0 && r.PressureRow(18, 1) < 925.0, "1 km ~ 900 hPa");
            Assert.IsTrue(r.PressureRow(18, 2) > 600.0 && r.PressureRow(18, 2) < 850.0, "3 km ~ 700 hPa");
            Assert.IsTrue(r.PressureRow(18, 3) > 250.0 && r.PressureRow(18, 3) < 400.0, "9 km ~ 300 hPa");
            // the float twin reads the same rows by the same rule (between rows, both hemispheres' sign applied by the caller)
            float[] pack = r.GpuPack();
            foreach (double d in new[] { 0.0, 7.3, 33.3, 48.0, 61.1, 89.9, 90.0 })
                for (int k = 0; k < 4; k++)
                {
                    float fe, fp;
                    ReDefinition.Atmospheres.Moisture.PackedSkeleton.ClimateWind(pack, (float)T.JetLatDeg, (float)d, (float)T.JetLatDeg, k, out fe, out fp);
                    r.At(k, d, T.JetLatDeg, T.JetLatDeg, out e, out p);
                    Assert.AreEqual(e, fe, 1e-4, "east at " + d + " level " + k);
                    Assert.AreEqual(p, fp, 1e-4, "pole at " + d + " level " + k);
                }
            // poleward wind is 0 at the equator at every level (the two-hemisphere mean), so the hemisphere sign makes no step there
            for (int k = 0; k < 4; k++) Assert.AreEqual(0.0, r.PoleRow(0, k), 1e-12);
        }

        // D-GF-134 (SURFACE-WIND-CHECK gate rows): on 80 OTHER UTs (half a spacing after the mean's own) the product wind's zonal-time mean
        // equals the sourced rows (rms <= 0.2 m/s at 10 m, <= 0.3 at level 2), the flux's <U^2> per 10 deg band equals the sourced mean square
        // (1.00 +- 0.03, on three disjoint sets of 80 OTHER UTs pooled), R > 0 in every row; recorded: the sd in time of [u] at 10 m at
        // 17.5 / 30 / 45 / 55 deg
        [TestMethod]
        public void TheSystemsMeanIsRemovedOnceAndTheFluxMeetsTheSourcedMeanSquare()
        {
            DynamicsReferenceTable T = DynamicsReferenceTable.Earth;
            Assert.AreEqual(51.1, T.Wind.MeanSquare10m(15.0), 1e-9, "source mean square 15 deg");
            Assert.AreEqual(100.0, T.Wind.MeanSquare10m(45.0), 1e-9, "source mean square 45 deg");
            Skeleton sk = NewSkeleton();
            SkeletonBody b = sk.Body;
            ClimateWindRows w = b.Wind;
            Assert.IsTrue(w.HasSystemMean);
            string rr = "R per row:";
            for (int i = 0; i < ClimateWindRows.Rows; i++)
            {
                Assert.IsTrue(w.UnresolvedRow(i) > 0.0, "R row " + i);
                rr += " " + w.UnresolvedRow(i).ToString("0.0");
            }
            Console.WriteLine(rr);
            int rows = ClimateWindRows.Rows, X = SystemMean.Longitudes, nt = SystemMean.Uts;
            double spacing = SystemMean.Spacing(b), sf = b.SpeedFactor;
            var mu = new double[rows * 4];
            var mv = new double[rows * 4];
            var u2 = new double[rows];
            var zonal = new double[nt, rows];
            var o = new SkeletonSample();
            for (int t = 0; t < nt; t++)
            {
                SkeletonSnapshot snap = sk.At((t + 1.5) * spacing);
                for (int h = 0; h < 2; h++)
                {
                    int hs = h == 0 ? 1 : -1;
                    for (int i = 0; i < rows; i++)
                    {
                        double lat = hs * Math.Min(i * 2.5, 89.999) * Math.PI / 180.0;
                        for (int x = 0; x < X; x++)
                        {
                            sk.Sample(snap, lat, -Math.PI + (x + 0.5) * 2.0 * Math.PI / X, o);
                            for (int k = 0; k < 4; k++)
                            {
                                mu[i * 4 + k] += o.WindE[k] / sf;
                                mv[i * 4 + k] += hs * o.WindN[k] / sf;
                            }
                            u2[i] += o.FluxSpeedE * o.FluxSpeedE;
                            zonal[t, i] += o.WindE[0] / sf / (2.0 * X);
                        }
                    }
                }
            }
            double cnt = nt * 2.0 * X, r0 = 0.0, r2 = 0.0;
            for (int i = 0; i < rows; i++)
            {
                double d0 = mu[i * 4] / cnt - w.EastRow(i, 0), p0 = mv[i * 4] / cnt - w.PoleRow(i, 0);
                double d2 = mu[i * 4 + 2] / cnt - w.EastRow(i, 2), p2 = mv[i * 4 + 2] / cnt - w.PoleRow(i, 2);
                r0 += d0 * d0 + p0 * p0;
                r2 += d2 * d2 + p2 * p2;
            }
            r0 = Math.Sqrt(r0 / rows);
            r2 = Math.Sqrt(r2 / rows);
            Console.WriteLine("closure rms (sampled mean - sourced): 10 m " + r0.ToString("0.000") + ", level 2 " + r2.ToString("0.000") + " m/s ref");
            string band = "<U^2> / M2 per band:";
            var ratios = new double[9];
            for (int bb = 0; bb < 9; bb++)
            {
                double su = 0.0, sm = 0.0;
                for (int i = 0; i < rows; i++)
                {
                    if (i * 2.5 < bb * 10.0 || i * 2.5 >= bb * 10.0 + 10.0) continue;
                    su += u2[i] / cnt;
                    sm += w.MeanSquareRow(i);
                }
                ratios[bb] = su / sm;
                band += " " + ratios[bb].ToString("0.000");
            }
            Console.WriteLine(band);
            string sd = "sd in time of [u] 10 m:";
            foreach (int i in new[] { 7, 12, 18, 22 })
            {
                double m = 0.0, q = 0.0;
                for (int t = 0; t < nt; t++) m += zonal[t, i] / nt;
                for (int t = 0; t < nt; t++) q += (zonal[t, i] - m) * (zonal[t, i] - m) / nt;
                sd += " " + (i * 2.5).ToString("0.0") + " deg " + Math.Sqrt(q).ToString("0.00");
            }
            Console.WriteLine(sd);
            // THE BAND RATIO'S ESTIMATOR: one set of 80 UTs has a sampling sd of ~0.02 per band (measured: sets at 1.25 / 1.5 / 1.75 spacings
            // gave 0.996 / 1.037 / 1.005 at 20-30 deg), so the 1.00 +- 0.03 bar is judged on the pool of three DISJOINT sets (240 UTs, none of
            // the mean's own), sd ~0.012; each set is reported
            var pooled = (double[])u2.Clone();
            foreach (double off in new[] { 1.25, 1.75 })
            {
                var q2 = new double[rows];
                for (int t = 0; t < nt; t++)
                {
                    SkeletonSnapshot snap = sk.At((t + off) * spacing);
                    for (int h = 0; h < 2; h++)
                        for (int i = 0; i < rows; i++)
                        {
                            double lat = (h == 0 ? 1 : -1) * Math.Min(i * 2.5, 89.999) * Math.PI / 180.0;
                            for (int x = 0; x < X; x++)
                            {
                                sk.Sample(snap, lat, -Math.PI + (x + 0.5) * 2.0 * Math.PI / X, o);
                                q2[i] += o.FluxSpeedE * o.FluxSpeedE;
                            }
                        }
                }
                string line = "spread set " + off.ToString("0.00") + ":";
                for (int bb = 0; bb < 9; bb++)
                {
                    double su = 0.0, sm = 0.0;
                    for (int i = 0; i < rows; i++)
                    {
                        if (i * 2.5 < bb * 10.0 || i * 2.5 >= bb * 10.0 + 10.0) continue;
                        su += q2[i] / cnt;
                        sm += w.MeanSquareRow(i);
                    }
                    line += " " + (su / sm).ToString("0.000");
                }
                Console.WriteLine(line);
                for (int i = 0; i < rows; i++) pooled[i] += q2[i];
            }
            string pl = "<U^2> / M2 per band, pooled 240 UTs:";
            for (int bb = 0; bb < 9; bb++)
            {
                double su = 0.0, sm = 0.0;
                for (int i = 0; i < rows; i++)
                {
                    if (i * 2.5 < bb * 10.0 || i * 2.5 >= bb * 10.0 + 10.0) continue;
                    su += pooled[i] / (3.0 * cnt);
                    sm += w.MeanSquareRow(i);
                }
                ratios[bb] = su / sm;
                pl += " " + ratios[bb].ToString("0.000");
            }
            Console.WriteLine(pl);
            Assert.IsTrue(r0 <= 0.2, "closure 10 m " + r0);
            Assert.IsTrue(r2 <= 0.3, "closure level 2 " + r2);
            for (int bb = 0; bb < 9; bb++) Assert.AreEqual(1.0, ratios[bb], 0.03, "band " + bb * 10);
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
            foreach (double v in life[SystemKind.CycloneNorwegian].Concat(life[SystemKind.CycloneShapiroKeyser]))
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

        // GEN-1 item 4 (GENERATOR-DESIGN rev 3, N14 / N15, 5.7 with check R5): every child is born by its relative rule, checked on the
        // parent's template at the child's birth UT (SkeletonCatalogue.ParentTemplateAt) by independent geometry. Polar low: the birth point
        // B lies on the line from P0 along -e_c, where P0 is on T's meridian 500-1 000 km reference-equivalent poleward of T (the frame is
        // azimuthal-equidistant about T, so T's meridian is the straight line along (sin Rot, cos Rot) in both hemispheres and frame length is
        // arc length); n(B) <= -2 Wc; water >= 0.9 at B. Secondary wave: B on the band axis at (0.3-0.5) Lc and poleward of
        // Belts.HighLatitude at its birth UT. Polar-low scale >= 200 km reference-equivalent. Three bodies: Kerbin, Laythe (another radius,
        // raster and water) and Kerbin tilted 23.4 deg (a seasonal phi_H). The gates must also REJECT: parents whose draw and age make
        // them a candidate but that got no child are counted (> 0 for both kinds over the bodies). The 60-key record is GenLookExplore's N14b.
        [TestMethod]
        public void ChildrenAreBornByTheirRelativeRules()
        {
            var bodies = new[]
            {
                Tuple.Create("Kerbin", NewSkeleton()),
                Tuple.Create("Laythe", new Skeleton(ReDefinition.Tests.Atmospheres.Modularity.ModBodyTests.BodyOf("Laythe"))),
                Tuple.Create("Kerbin tilted 23.4 deg", new Skeleton(new SkeletonBody(Sheet(), KerbinRadius, 0.4084, KerbinYear, Seed, Raster()))),
            };
            int polarAll = 0, secondaryAll = 0, rejPolar = 0, rejSecondary = 0;
            foreach (var bd in bodies)
            {
                int p, s, rp, rs;
                CheckChildren(bd.Item1, bd.Item2, out p, out s, out rp, out rs);
                polarAll += p;
                secondaryAll += s;
                rejPolar += rp;
                rejSecondary += rs;
            }
            Assert.IsTrue(polarAll > 0 && secondaryAll > 0, "both child classes occur");
            Assert.IsTrue(rejPolar > 0 && rejSecondary > 0, "the gates reject candidates: polar " + rejPolar + ", secondary " + rejSecondary);
        }

        private static void CheckChildren(string name, Skeleton sk, out int polar, out int secondary, out int rejPolar, out int rejSecondary)
        {
            SkeletonBody b = sk.Body;
            DynamicsReferenceTable T = b.Ref;
            double dMin = b.BodyLength(SkeletonCatalogue.PolarLowOffsetMinE), dMax = b.BodyLength(SkeletonCatalogue.PolarLowOffsetMinE + SkeletonCatalogue.PolarLowOffsetSpanE);
            double scaleMin = b.BodyLength(SkeletonCatalogue.PolarLowMinScaleE);
            var seen = new HashSet<long>();
            var seenParent = new HashSet<long>();
            polar = secondary = rejPolar = rejSecondary = 0;
            int candPolar = 0, candSecondary = 0, parentN = 0;
            double parentLat = 0.0, declMax = 0.0;
            double tMin = double.MaxValue, tMax = 0.0;
            foreach (double ut in SpreadUts(60, 0xB1A7UL))
            {
                SkeletonSnapshot s = sk.At(ut);
                // candidates by draw and age (SkeletonCatalogue.AddCyclones / AddChild), counted once per parent
                foreach (SkeletonSystem p in s.Systems)
                {
                    if ((p.Kind != SystemKind.CycloneNorwegian && p.Kind != SystemKind.CycloneShapiroKeyser) || p.HeadOnly) continue;
                    double u = p.Age;
                    parentLat += Math.Abs(p.LatRad);
                    parentN++;
                    declMax = Math.Max(declMax, Math.Abs(s.DeclinationLag));
                    if (AtmoSim.Core.Hash.Draw(p.DrawHash, 37) < T.PolarLowShare && u >= T.PolarLowBirthAge && u <= T.PolarLowEndAge && seenParent.Add(p.Id))
                    {
                        candPolar++;
                        if (!s.Systems.Any(q => q.ParentId == p.Id && q.Kind == SystemKind.PolarLow)) rejPolar++;
                    }
                    if (AtmoSim.Core.Hash.Draw(p.DrawHash, 40) < T.SecondaryShare && u >= T.SecondaryBirthAge && seenParent.Add(-1 - p.Id))
                    {
                        candSecondary++;
                        if (!s.Systems.Any(q => q.ParentId == p.Id && q.Kind == SystemKind.SecondaryWave)) rejSecondary++;
                    }
                }
                foreach (SkeletonSystem y in s.Systems)
                {
                    if (y.Kind != SystemKind.PolarLow && y.Kind != SystemKind.SecondaryWave) continue;
                    if (!seen.Add(y.Id)) continue;
                    SkeletonSystem p = s.Systems.First(q => q.Id == y.ParentId);
                    double tb = y.Entity.BirthUt;
                    CycloneTemplate pt;
                    Assert.IsTrue(sk.Catalogue.ParentTemplateAt(p, tb, out pt), "the parent's template at the child's birth");
                    Vec3d a = y.Entity.BirthAnchor;
                    double latB = Math.Atan2(a.Z, Math.Sqrt(a.X * a.X + a.Y * a.Y)), lonB = Math.Atan2(a.Y, a.X);
                    double bx, by;
                    CycloneTemplates.LatLonToFrame(pt, latB, lonB, out bx, out by);
                    double along = bx * -pt.SinTc + by * -pt.CosTc;
                    double nRaw = bx * pt.CosTc + by * -pt.SinTc;
                    if (y.Kind == SystemKind.PolarLow)
                    {
                        polar++;
                        double n = nRaw - pt.Kappa * along * along;
                        Assert.IsTrue(n <= -2.0 * pt.Wc + 1e-6 * pt.Wc, "polar low on the cold side: n / Wc " + n / pt.Wc);
                        Assert.IsTrue(b.WaterAt(latB, lonB) >= 0.9, "polar low over water: " + b.WaterAt(latB, lonB));
                        // B = t (sin Rot, cos Rot) - s e_c, e_c = (cos Tc, -sin Tc)
                        double sr = Math.Sin(pt.Rot), cr = Math.Cos(pt.Rot);
                        double det = sr * pt.SinTc + cr * pt.CosTc;
                        double t = (bx * pt.SinTc + by * pt.CosTc) / det, sc = (sr * by - cr * bx) / det;
                        tMin = Math.Min(tMin, t);
                        tMax = Math.Max(tMax, t);
                        Assert.IsTrue(t >= dMin * (1.0 - 1e-6) && t <= dMax * (1.0 + 1e-6), "poleward offset of P0 " + t / 1000.0 + " km, band " + dMin / 1000.0 + "-" + dMax / 1000.0);
                        Assert.IsTrue(sc >= -1e-6 * pt.Wc, "the step from P0 goes along -e_c: " + sc);
                        Assert.IsTrue(y.RadiusM >= scaleMin * (1.0 - 1e-12), name + ": polar-low scale " + y.RadiusM + " m below 200 km reference-equivalent " + scaleMin);
                    }
                    else
                    {
                        secondary++;
                        Assert.AreEqual(0.0, nRaw, 1e-6 * pt.Lc, "secondary wave on the band axis");
                        Assert.IsTrue(along >= 0.3 * pt.Lc * (1.0 - 1e-6) && along <= 0.5 * pt.Lc * (1.0 + 1e-6), "secondary wave at (0.3-0.5) Lc: " + along / pt.Lc);
                        double hl = y.Hs * Belts.HighLatitude(b, y.Hs, b.DeclinationLag(tb));
                        Assert.IsTrue(y.Hs * latB >= hl - 1e-12, "secondary wave poleward of the subtropical highs: " + (latB * 180.0 / Math.PI) + " vs " + (hl * 180.0 / Math.PI));
                    }
                }
            }
            Console.WriteLine(name + ", children over 60 UTs: polar lows " + polar + " (P0 offset " + (tMin / 1000.0).ToString("0.0") + "-" + (tMax / 1000.0).ToString("0.0")
                              + " km body; candidate parents " + candPolar + ", rejected " + rejPolar + "), secondary waves " + secondary + " (candidates " + candSecondary
                              + ", rejected " + rejSecondary + "); parents' mean |lat| " + (parentLat / Math.Max(1, parentN) * 180.0 / Math.PI).ToString("0.000")
                              + " deg, largest |declination lag| " + (declMax * 180.0 / Math.PI).ToString("0.00") + " deg");
        }

        // GEN-1 item 4 check F5: the twin copies' literals equal the C# constants (Belts' meander and width waves, CycloneTemplates.ClipFade)
        // in PackedSkeleton.cs, RdfSkeleton.cginc and I1Regime.cginc. The shaders are otherwise pinned only by the GPU parity scene.
        [TestMethod]
        public void TheTwinCopiesCarryTheBeltAndClipConstants()
        {
            string root = ReDefinition.Tests.Atmospheres.WeatherState.P17I1LayoutTests.RepoRoot();
            string shaders = System.IO.Path.Combine(root, "unity", "Assets", "ReDefinitionAtmospheres", "Shaders");
            var files = new[]
            {
                System.IO.Path.Combine(root, "src", "Atmospheres", "Moisture", "PackedSkeleton.cs"),
                System.IO.Path.Combine(shaders, "RdfSkeleton.cginc"),
                System.IO.Path.Combine(shaders, "I1Regime.cginc"),
            };
            double[] meander = { Belts.Meander0, Belts.Meander1, Belts.Meander2, Belts.Meander3 };
            double[] width = { Belts.WidthWave0, Belts.WidthWave1, Belts.WidthMin, Belts.WidthMax };
            const string num = @"([0-9]+\.[0-9]+)f?";
            foreach (string path in files)
            {
                string text = System.IO.File.ReadAllText(path);
                string file = System.IO.Path.GetFileName(path);
                // the meander statement up to its ';' (PackedSkeleton spans two lines)
                int m0 = text.IndexOf("float mer =", StringComparison.Ordinal);
                Assert.IsTrue(m0 >= 0, file + ": no meander statement");
                string mer = text.Substring(m0, text.IndexOf(';', m0) - m0);
                double[] got = System.Text.RegularExpressions.Regex.Matches(mer, num + @"\s*\*\s*(?:Fm\.Sin|sin)\(").Cast<System.Text.RegularExpressions.Match>()
                    .Select(x => double.Parse(x.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                CollectionAssert.AreEqual(meander, got, file + ": meander amplitudes " + string.Join(", ", got));
                int w0 = text.IndexOf("float wmv =", StringComparison.Ordinal);
                Assert.IsTrue(w0 >= 0, file + ": no width statement");
                string wmv = text.Substring(w0, text.IndexOf(';', w0) - w0);
                var amps = System.Text.RegularExpressions.Regex.Matches(wmv, num + @"\s*\*\s*(?:Fm\.Sin|sin)\(").Cast<System.Text.RegularExpressions.Match>()
                    .Select(x => double.Parse(x.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToList();
                System.Text.RegularExpressions.Match cl = System.Text.RegularExpressions.Regex.Match(wmv, @",\s*" + num + @",\s*" + num + @"\)\s*$");
                Assert.IsTrue(cl.Success, file + ": no clamp bounds in " + wmv);
                amps.Add(double.Parse(cl.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
                amps.Add(double.Parse(cl.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
                CollectionAssert.AreEqual(width, amps, file + ": width modulation " + string.Join(", ", amps));
                var fades = System.Text.RegularExpressions.Regex.Matches(text, @"clipLat\s*-\s*" + num).Cast<System.Text.RegularExpressions.Match>()
                    .Select(x => double.Parse(x.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                Assert.IsTrue(fades.Length > 0, file + ": no clip fade");
                foreach (double f in fades) Assert.AreEqual(CycloneTemplates.ClipFade, f, 0.0, file + ": clip fade");
                // the subtropical width: the table's SubWidth2 times (1 + SubWidthWave sin), no literal base width (generator audit #12)
                System.Text.RegularExpressions.Match sw = System.Text.RegularExpressions.Regex.Match(text, @"subW2 = ([^;]*)" + @"\(4");
                Assert.IsTrue(sw.Success, file + ": no subtropical width statement");
                string swText = sw.Groups[1].Value;
                StringAssert.Contains(swText, "SubWidth2", file + ": the base width is the table's SubWidth2: " + swText);
                Assert.IsFalse(swText.Contains("0.0256"), file + ": literal base width " + swText);
                System.Text.RegularExpressions.Match sa = System.Text.RegularExpressions.Regex.Match(swText, num + @"\s*\*\s*(?:Fm\.Sin|sin)$");
                Assert.IsTrue(sa.Success, file + ": no width wave in " + swText);
                Assert.AreEqual(Belts.SubWidthWave, double.Parse(sa.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture), 0.0, file + ": width wave");
            }
            Assert.AreEqual(0.5 / 1.4, Belts.SubWidthWave, 1e-9, "the old 0.0256 (1.4 + 0.5 sin) about the table's 0.0256 x 1.4");
            Assert.AreEqual(0.0256 * 1.4, DynamicsReferenceTable.Earth.SubWidth2, 0.0, "the table's mean subtropical width");
        }

        // generator audit 2026-12-21 #9 (G3): the hemisphere's winter weight is the lagged declination over the BODY's obliquity, so it
        // reaches 1 at the hemisphere's solstice on any tilt. Independent form: -hs dLag / obliquity = hs cos(2 pi (ut / year - lag)). On a
        // 10 deg body the old divisor 0.4084 (Earth's 23.4 deg) gave at most 0.43; on a 40 deg body it saturated over 59 % of the half
        // year. Obliquity 0 keeps 0.
        [TestMethod]
        public void TheWinterWeightFollowsTheBodysObliquity()
        {
            foreach (double tiltDeg in new[] { 10.0, 23.4, 40.0 })
            {
                var b = new SkeletonBody(Sheet(), KerbinRadius, tiltDeg * Math.PI / 180.0, KerbinYear, Seed, Raster());
                double lag = b.Ref.CirculationLagYearFraction, worst = 0.0, peakN = 0.0;
                for (int i = 0; i < 400; i++)
                {
                    double ut = 1e7 + KerbinYear * i / 400.0;
                    double x = 2.0 * Math.PI * (ut / KerbinYear - Math.Floor(ut / KerbinYear)) - 2.0 * Math.PI * lag;
                    for (int hs = -1; hs <= 1; hs += 2)
                    {
                        double want = Math.Max(0.0, Math.Min(1.0, hs * Math.Cos(x)));
                        double got = Belts.Winter(b, hs, ut);
                        worst = Math.Max(worst, Math.Abs(got - want));
                        if (hs == 1) peakN = Math.Max(peakN, got);
                    }
                }
                Console.WriteLine("obliquity " + tiltDeg + " deg: northern winter weight peak " + peakN.ToString("0.0000") + ", worst error " + worst.ToString("0.0e+0"));
                Assert.IsTrue(worst < 1e-9, tiltDeg + " deg: the winter weight is hs cos(phase), worst error " + worst);
                Assert.IsTrue(peakN > 0.999, tiltDeg + " deg: the winter weight reaches 1 at the solstice");
            }
            Assert.AreEqual(0.0, Belts.Winter(Kerbin(), 1, 1e7 + 0.3 * KerbinYear), "obliquity 0: no winter");
        }

        // generator audit 2026-12-21 #10: a tropical cyclone's extratropical fade runs over [phi_H, phi_H + 10 deg] of the body's seasonal
        // subtropical-high latitude (phi_H = SubtropicalLatDeg + BeltSeasonFactor hs dLag), not over a fixed 30-40 deg. Every TC's window is
        // recomputed from its age, place and the snapshot's declination on a 40 deg body (phi_H 21-39 deg) and on Kerbin (phi_H 30 deg, the
        // old fade bit for bit). The 40 deg body must hold TCs whose fixed-fade window differs, or the check would not see the rule.
        [TestMethod]
        public void TheTropicalCycloneFadeFollowsTheBodysSubtropicalHighs()
        {
            var bodies = new[]
            {
                Tuple.Create("Kerbin", Kerbin()),
                Tuple.Create("Kerbin tilted 40 deg", new SkeletonBody(Sheet(), KerbinRadius, 40.0 * Math.PI / 180.0, KerbinYear, Seed, Raster())),
            };
            const double deg = Math.PI / 180.0;
            foreach (var bd in bodies)
            {
                SkeletonBody b = bd.Item2;
                var sk = new Skeleton(b);
                int tcs = 0, differ = 0;
                double worst = 0.0;
                for (int i = 0; i < 96; i++)
                {
                    double ut = 1e7 + Math.Floor(KerbinYear * i / 96.0 / 600.0) * 600.0;
                    SkeletonSnapshot s = sk.At(ut);
                    foreach (SkeletonSystem y in s.Systems)
                    {
                        if (y.Kind != SystemKind.TropicalCyclone) continue;
                        tcs++;
                        double la = Math.Abs(y.LatRad), v = y.Age;
                        double phiH = y.Hs * Belts.HighLatitude(b, y.Hs, b.DeclinationLag(ut));
                        double life = AtmoSim.Core.DMath.SmoothStep(0.0, 0.3, v) * (1.0 - AtmoSim.Core.DMath.SmoothStep(0.7, 1.0, v))
                                      * (0.3 + 0.7 * b.WaterAt(y.LatRad, y.LonRad));
                        double want = life * (1.0 - AtmoSim.Core.DMath.SmoothStep(phiH, phiH + 10.0 * deg, la));
                        double fixedFade = life * (1.0 - AtmoSim.Core.DMath.SmoothStep(30.0 * deg, 40.0 * deg, la));
                        worst = Math.Max(worst, Math.Abs(y.Window - want));
                        if (Math.Abs(fixedFade - want) > 0.01) differ++;
                    }
                }
                Console.WriteLine(bd.Item1 + ": " + tcs + " TC states over one year, window worst error " + worst.ToString("0.0e+0") + ", " + differ
                                  + " differ from the fixed 30-40 deg fade by > 0.01");
                Assert.IsTrue(tcs > 0, bd.Item1 + ": TCs occur");
                Assert.IsTrue(worst < 1e-12, bd.Item1 + ": the window follows phi_H");
                if (b.ObliquityRad == 0.0) Assert.AreEqual(0, differ, "obliquity 0: the old fade unchanged");
                else Assert.IsTrue(differ > 0, bd.Item1 + ": the seasonal phi_H moves some windows");
            }
        }

        [TestMethod]
        public void NorwegianAndShapiroKeyserCyclonesRunThroughTheirStages()
        {
            Skeleton sk = NewSkeleton();
            var stages = new Dictionary<string, int>();
            foreach (double ut in SpreadUts(120, 0x57A9UL))
            {
                SkeletonSnapshot s = sk.At(ut);
                foreach (SkeletonSystem y in s.Systems)
                {
                    if (y.Kind != SystemKind.CycloneNorwegian && y.Kind != SystemKind.CycloneShapiroKeyser) continue;
                    string key = y.Kind + "/" + y.Stage;
                    int c;
                    stages.TryGetValue(key, out c);
                    stages[key] = c + 1;
                }
            }
            Console.WriteLine(string.Join(", ", stages.OrderBy(kv => kv.Key).Select(kv => kv.Key + " " + kv.Value)));
            foreach (string k in new[] { "CycloneNorwegian/wave", "CycloneNorwegian/mature", "CycloneNorwegian/occluded", "CycloneNorwegian/decay", "CycloneShapiroKeyser/wave", "CycloneShapiroKeyser/fracture",
                         "CycloneShapiroKeyser/bent-back", "CycloneShapiroKeyser/seclusion", "CycloneShapiroKeyser/decay" })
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
            SkeletonSystem y = FirstOf(sk, q => q.Kind == SystemKind.CycloneNorwegian && q.Stage == "mature" && q.Window > 0.8 && q.Hs > 0, out s);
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
            SkeletonSystem y = FirstOf(sk, q => q.Kind == SystemKind.CycloneNorwegian && q.Stage == "occluded" && q.Window > 0.5, out s);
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
            // B from Willoughby & Rahn 2004: 1.31 +- 0.36
            Assert.IsTrue(tc.B >= 1.31 - 0.36 - 1e-12 && tc.B <= 1.31 + 0.36 + 1e-12, "B " + tc.B);
            // the TC's pressure deficit enters the pressure output (fix): Holland's -dp (1 - exp(-(R/r)^B)), -dp at the centre; in Sample the
            // centre lies that much below the ring at 8 RMW (other systems add their own pressure to both)
            Assert.AreEqual(-tc.DeficitE * tc.W, TropicalCyclones.PressureE(tc, 1.0, sk.Body.Sh), 1e-6 * tc.DeficitE);
            var o = new SkeletonSample();
            sk.Sample(s, y.LatRad, y.LonRad, o);
            double pCentre = o.PressurePa;
            double d8 = 8.0 * tc.RmwM / KerbinRadius;
            sk.Sample(s, y.LatRad + d8, y.LonRad, o);
            double pRing = o.PressurePa, tcRing = TropicalCyclones.PressureE(tc, 8.0 * tc.RmwM, sk.Body.Sh);
            Console.WriteLine("TC pressure: centre " + pCentre.ToString("0") + " Pa, 8 RMW north " + pRing.ToString("0") + " Pa (TC part there " + tcRing.ToString("0") +
                              "; deficit x window " + (tc.DeficitE * tc.W).ToString("0") + ")");
            Assert.AreEqual(-tc.DeficitE * tc.W - tcRing, pCentre - pRing, 0.1 * tc.DeficitE * tc.W);
            // T7-like (P18 fix C3): the w on a ring at 4 RMW through Sample has one maximum per band (grid-L2 band width)
            var w = new List<double>();
            for (int k = 0; k < 360; k++)
            {
                double a = k * Math.PI / 180.0, d = 4.0 * tc.RmwM / KerbinRadius;
                double lat = y.LatRad + d * Math.Cos(a), lon = y.LonRad + d * Math.Sin(a) / Math.Cos(y.LatRad);
                sk.Sample(s, lat, lon, o);
                w.Add(o.WTc[0]);
            }
            int maxima = RingMaxima(w);
            Console.WriteLine("band w maxima on the 4 RMW ring through Sample: " + maxima + " (bands " + tc.Bands + ")");
            Assert.AreEqual(tc.Bands, maxima, "one maximum per band");
        }

        // maxima of a closed ring above 0.2 of its largest value
        private static int RingMaxima(List<double> w)
        {
            int n = w.Count, maxima = 0;
            double top = w.Max();
            for (int k = 0; k < n; k++)
                if (w[k] > w[(k + n - 1) % n] && w[k] >= w[(k + 1) % n] && w[k] > 0.2 * top) maxima++;
            return maxima;
        }

        // P18 fix C3 over many TCs: the band forcing at 3, 4, 5 and 6 RMW (T7's 3-6 RMW) has one maximum per band on each ring; the grid-L0
        // width (the first round's rule) is reported beside it
        [TestMethod]
        public void EveryTcRingAtThreeToSixRmwHasOneMaximumPerBand()
        {
            Skeleton sk = NewSkeleton();
            var tcs = new List<TropicalCycloneState>();
            foreach (double ut in SpreadUts(400, 0x7C7CUL))
                foreach (SkeletonSystem y in sk.At(ut).Systems)
                    if (y.Kind == SystemKind.TropicalCyclone && tcs.Count < 40) tcs.Add(y.Tc);
            Assert.IsTrue(tcs.Count >= 20, "TCs found: " + tcs.Count);
            int rings = 0, hitL2 = 0, hitL0 = 0;
            foreach (TropicalCycloneState tc0 in tcs)
            {
                foreach (double rn in new[] { 3.0, 4.0, 5.0, 6.0 })
                {
                    rings++;
                    var wL2 = new List<double>();
                    var wL0 = new List<double>();
                    TropicalCycloneState l0 = tc0;
                    l0.MinW = sk.Body.MinWidthM;
                    for (int k = 0; k < 720; k++)
                    {
                        double bearing = k * Math.PI / 360.0;
                        wL2.Add(TropicalCyclones.BandForcing(sk.Body, tc0, rn * tc0.RmwM, bearing));
                        wL0.Add(TropicalCyclones.BandForcing(sk.Body, l0, rn * tc0.RmwM, bearing));
                    }
                    if (RingMaxima(wL2) == tc0.Bands) hitL2++;
                    if (RingMaxima(wL0) == tc0.Bands) hitL0++;
                }
            }
            Console.WriteLine("rings at 3-6 RMW with one maximum per band: grid-L2 width " + hitL2 + " of " + rings + ", grid-L0 width (first round) " + hitL0 + " of " + rings +
                              "; L2 width " + sk.Body.MinWidthL2M.ToString("0") + " m, L0 width " + sk.Body.MinWidthM.ToString("0") + " m");
            Assert.IsTrue(hitL2 >= 0.9 * rings, "one maximum per band on >= 90 % of the rings");
        }

        // P18 fix C2: the track memo holds the listed systems only and stays inside P10-v4's RAM row (1 024 x 504 x 24 B)
        [TestMethod]
        public void TheTrackMemoForgetsDeadTracksAndStaysInsideTheRamRow()
        {
            Skeleton sk = NewSkeleton();
            long worstStates = 0;
            int worstEntities = 0, longest = 0, tracked = 0;
            double[] uts = SpreadUts(300, 0x3E30UL);
            // sequential (warm memo) then the same UTs again in random order
            var all = uts.OrderBy(u => u).Concat(uts).ToArray();
            foreach (double ut in all)
            {
                SkeletonSnapshot s = sk.At(ut);
                AdvectTracks t = sk.Catalogue.Advect.Tracks;
                tracked = s.Systems.Count(y => y.Tracked);
                Assert.IsTrue(t.MemoEntities <= tracked, "memo " + t.MemoEntities + " > listed tracked " + tracked + " at UT " + ut);
                worstEntities = Math.Max(worstEntities, t.MemoEntities);
                worstStates = Math.Max(worstStates, t.MemoStates);
                longest = Math.Max(longest, t.MemoLongestTrack);
            }
            long bytes = worstStates * 24L;
            double tcLifeMax = sk.Body.Ref.TcLifeMaxE / sk.Body.St;
            Console.WriteLine("track memo: at most " + worstEntities + " tracks, " + worstStates + " states = " + (bytes / 1e6).ToString("0.00") + " MB (row " +
                              (SkeletonLayout.TrackMemoBytes / 1e6).ToString("0.0") + " MB); longest track " + longest + " states; TC life max " +
                              (tcLifeMax / 3600.0).ToString("0.0") + " h = " + Math.Ceiling(tcLifeMax / 300.0) + " steps (row: 504 per track)");
            Assert.IsTrue(worstEntities <= SkeletonLayout.TrackMemoEntities);
            Assert.IsTrue(bytes <= SkeletonLayout.TrackMemoBytes, "memo bytes inside the row");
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
                Assert.IsTrue(Math.Abs(o.WOrographic) <= u * 2000.0 / sk.Body.SkeletonTexelM + 1e-9, "bounded (the slope's own step, D-GF-39)");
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
