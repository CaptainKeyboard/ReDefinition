using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Tests.Atmospheres.BodyParameters;
using ReDefinition.Tests.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.MoistureTests
{
    // inside the namespace: a referenced game assembly has a global-namespace Trajectory
    using ReDefinition.Atmospheres.Advection;

    // S0 P19 GPU RDF MOISTURE AND KEYFRAMES (S0-PLAN P19: "Out: back trajectories per texel and level (4.1 step rule); keyframes on the 600 s
    // lattice split over frames. Done: parity CPU vs GPU <= 0.01; step-doubling error <= 0.25 texel."). Kerbin with the home raster (P11),
    // s_v 3.5 (product). The analytic GPU kernel and its float-twin parity were removed (D-GF-38); the production
    // trace is the gridded one (GridRdfTests). Here: the skeleton packing, the HLSL constants and the analytic double reference.
    [TestClass]
    public class P19RdfTests
    {
        private const double KerbinRadius = 600000.0, KerbinSiderealDay = 21549.425, KerbinYear = 9203544.6;
        private const ulong Seed = 0x5EEDUL;
        private static readonly object Gate = new object();
        private static SkeletonBody body;
        private static Skeleton sk;

        internal static Skeleton Kerbin()
        {
            lock (Gate)
            {
                if (sk != null) return sk;
                ScaleSheet sheet = ScaleSheet.ForHomeBody(KerbinRadius, KerbinSiderealDay, true, true, 101.325, ScaleSheet.ProductVariant);
                TerrainRaster r = P11TerrainRasterTests.HomeRaster();
                r.Derive(sheet);
                body = new SkeletonBody(sheet, KerbinRadius, 0.0, KerbinYear, Seed, r, true, Modularity.StockBodies.Weather("Kerbin"));
                return sk = new Skeleton(body);
            }
        }

        // keyframe UTs on the 600 s lattice, spread over ~240 Kerbin days. P19 R3: the base is itself a lattice UT (1e7 is not: 1e7 mod 600 =
        // 400, so the double twin read the catalogue at keyUt - age while the packed slots held keyUt + 50 s - age; that 50 s offset was the
        // round-2 "parity miss", see P19-REPORT round 3)
        internal static double[] KeyUts(int n, int salt)
        {
            var rng = new Random(salt);
            var u = new double[n];
            double base0 = Math.Floor(1e7 / WeatherLattice.Reference.KeyframeSeconds) * WeatherLattice.Reference.KeyframeSeconds;
            for (int i = 0; i < n; i++) u[i] = base0 + Math.Floor(rng.NextDouble() * 240.0 * KerbinSiderealDay / WeatherLattice.Reference.KeyframeSeconds) * WeatherLattice.Reference.KeyframeSeconds;
            return u;
        }

        internal static void Arrival(int texel, out double lat, out double lon)
        {
            double la, lo;
            L0Cube.LatLon(texel, out la, out lo);
            lat = la * Math.PI / 180.0;
            lon = lo * Math.PI / 180.0;
        }

        // ================================================================ the schedule (P2-v4 4.1)

        [TestMethod]
        public void TheScheduleLiesOnTheLatticeAndFollowsThePlanRule()
        {
            Skeleton s = Kerbin();
            RdfSchedule sch = RdfSchedule.GridL0(s.Body.St);
            double w0 = RdfReference.WindowL0E / s.Body.St, dt0 = RdfReference.Dt0E / s.Body.St, tau = RdfReference.StepGrowthE / s.Body.St;
            int plan = RdfSchedule.PlanStepCount(s.Body.St, RdfReference.WindowL0E);
            Console.WriteLine("s_t " + s.Body.St.ToString("0.0000", CultureInfo.InvariantCulture) + "; W0 body " + w0.ToString("0", CultureInfo.InvariantCulture)
                              + " s; dt0 body " + dt0.ToString("0.00", CultureInfo.InvariantCulture) + " s; steps " + sch.Steps + " (plan formula " + plan
                              + "); window " + sch.Window + " s; RK2 evaluations per trajectory " + (2 * sch.Steps + 1) + "; distinct lattice UTs "
                              + sch.Offsets().Length + "; last dt " + sch.Dt[sch.Steps - 1] + " s");
            Assert.IsTrue(sch.Window >= w0 - 2.0 * WeatherLattice.Reference.PackSeconds, "window reaches W0 within one step unit");
            Assert.IsTrue(Math.Abs(sch.Steps - plan) <= 5, "step count near the plan's formula");
            double s0 = 0.0;
            for (int j = 0; j < sch.Steps; j++)
            {
                double unit = 2.0 * WeatherLattice.Reference.PackSeconds;
                Assert.AreEqual(0.0, Math.IEEERemainder(sch.Dt[j], unit), 1e-9, "dt a multiple of two lattice spacings");
                double raw = dt0 * (1.0 + s0 / tau);
                Assert.IsTrue(Math.Abs(sch.Dt[j] - raw) <= 0.5 * unit + 1e-9 || sch.Dt[j] == unit, "rounded to the nearest unit");
                Assert.AreEqual(s0 / WeatherLattice.Reference.PackSeconds, sch.StartOffset[j], 1e-9);
                Assert.AreEqual((s0 + 0.5 * sch.Dt[j]) / WeatherLattice.Reference.PackSeconds, sch.MidOffset[j], 1e-9);
                s0 += sch.Dt[j];
                Assert.AreEqual(s0 / WeatherLattice.Reference.PackSeconds, sch.EndOffset[j], 1e-9);
            }
            // the held set spans the bracket plus one ahead at level 3: 2 x dk_3 = 64 lattice units beyond the window (P19-CHECK F4)
            int dk3 = (int)(WeatherLattice.Reference.KeyframeStep(3) / WeatherLattice.Reference.PackSeconds);
            Console.WriteLine("slot ring: " + (sch.OriginOffset + 2 * dk3) + " of " + RdfPackLayout.SlotCount + " slots needed");
            Assert.IsTrue(sch.OriginOffset + 2 * dk3 < RdfPackLayout.SlotCount, "the window plus two level-3 keyframe steps fits the slot ring");
        }

        // ================================================================ the HLSL constants

        private static Dictionary<string, double> Defines(string file)
        {
            string text = File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", file));
            var d = new Dictionary<string, double>();
            foreach (Match m in Regex.Matches(text, @"#define\s+((?:SR|RDF)_\w+)\s+(-?[0-9.]+)\s*$", RegexOptions.Multiline))
                d[m.Groups[1].Value] = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            return d;
        }

        private static double ConstOf(Type t, string name)
        {
            FieldInfo f = t.GetField(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
            Assert.IsNotNull(f, t.Name + "." + name + " missing");
            return Convert.ToDouble(f.GetValue(null), CultureInfo.InvariantCulture);
        }

        [TestMethod]
        public void TheHlslDefinesEqualTheCpuConstants()
        {
            var d = Defines("RdfSkeleton.cginc");
            // D-RDF-3: the RdfReference defines moved into the include both RDF computes share
            foreach (var kv in Defines("RdfTraceCommon.cginc")) d[kv.Key] = kv.Value;
            int n = 0;
            foreach (var kv in d)
            {
                string key = kv.Key;
                double cpu;
                if (key == "RDF_PI" || key == "RDF_TWO_PI" || key == "RDF_HALF_PI")
                {
                    Assert.AreEqual(key == "RDF_PI" ? Math.PI : (key == "RDF_TWO_PI" ? 2.0 * Math.PI : 0.5 * Math.PI), kv.Value, 1e-7, key);
                    continue;
                }
                if (key == "RDF_CUBE_N")
                {
                    Assert.AreEqual(L0Cube.N, kv.Value, key);
                    continue;
                }
                // D-MOD-1 G1: the only numeric SR_ define left is the layout's balance-cell count (the table values travel in _RdfDyn)
                if (key == "SR_BalanceCells") cpu = SkeletonLayout.BalanceCells;
                else
                {
                    string name = key.Substring(4);
                    FieldInfo f = typeof(RdfReference).GetField(name, BindingFlags.Static | BindingFlags.NonPublic);
                    cpu = f != null ? ConstOf(typeof(RdfReference), name) : ConstOf(typeof(RdfPackLayout), name);
                }
                Assert.AreEqual(cpu, kv.Value, 1e-9 * Math.Max(1.0, Math.Abs(cpu)), key);
                n++;
            }
            string sk = File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", "RdfSkeleton.cginc"));
            Assert.AreEqual(CycloneTemplates.BumpCut, double.Parse(Regex.Match(sk, @"#define\s+SK_BumpCut\s+(\S+)").Groups[1].Value, CultureInfo.InvariantCulture));
            Assert.AreEqual(Skeleton.HighCut, double.Parse(Regex.Match(sk, @"#define\s+SK_HighCut\s+(\S+)").Groups[1].Value, CultureInfo.InvariantCulture));
            Console.WriteLine(n + " defines equal their C# constants (+ SK_BumpCut, SK_HighCut)");
            // D-GF-39: the skeleton's own texel (the orographic slope step and the minimum width) is the calibrated 256 grid's, on the CPU
            // and in the body constants the GPU twins read (c[8]), whatever the grid L0 size
            SkeletonBody kb = Kerbin().Body;
            Assert.AreEqual(0.5 * Math.PI / 256.0 * kb.RadiusM, kb.SkeletonTexelM, 1e-6, "the skeleton texel stays on the 256 grid");
            Assert.AreEqual((float)kb.SkeletonTexelM, RdfPack.Body(kb)[8], "c[8] carries the skeleton texel");
            Assert.AreEqual(3.0 * kb.SkeletonTexelM, kb.MinWidthM, 1e-6);
            Assert.IsTrue(n >= 10);
            // D-MOD-1 G1: every SR_<name> of the dynamics reference table is RDF_D(i) with i its index in DynamicsReferenceTable.GpuNames, the
            // array size equals GpuFloat4, and no SR_ value is a numeric define any more (except the layout's SR_BalanceCells)
            var map = new Dictionary<string, int>();
            foreach (Match m in Regex.Matches(sk, @"#define\s+SR_(\w+)\s+RDF_D\((\d+)\)\s*$", RegexOptions.Multiline))
                map[m.Groups[1].Value] = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            string[] names = DynamicsReferenceTable.GpuNames;
            Assert.AreEqual(names.Length, map.Count, "one SR_ macro per table value");
            for (int i = 0; i < names.Length; i++)
            {
                Assert.IsTrue(map.ContainsKey(names[i]), "SR_" + names[i] + " missing");
                Assert.AreEqual(i, map[names[i]], "SR_" + names[i] + " index");
            }
            Assert.IsTrue(Regex.IsMatch(sk, @"float4\s+_RdfDyn\[" + DynamicsReferenceTable.GpuFloat4 + @"\]"), "the _RdfDyn array size");
            // D-GF-123: the body's climatological wind rows travel in _RdfWind (ClimateWindRows.GpuPack); its size, row count and step
            Assert.IsTrue(Regex.IsMatch(sk, @"float4\s+_RdfWind\[" + ClimateWindRows.GpuFloat4 + @"\]"), "the _RdfWind array size");
            Assert.AreEqual(ClimateWindRows.Rows, double.Parse(Regex.Match(sk, @"#define\s+SK_WindRows\s+(\S+)").Groups[1].Value, CultureInfo.InvariantCulture));
            Assert.AreEqual(ClimateWindRows.InvStepF, float.Parse(Regex.Match(sk, @"#define\s+SK_WindInvStep\s+(\S+)").Groups[1].Value, CultureInfo.InvariantCulture));
            Assert.AreEqual(1.0 / ClimateWindRows.StepDeg, ClimateWindRows.InvStepF, 1e-7);
            Assert.AreEqual(ClimateWindRows.GpuFloat4 * 4, kb.Wind.GpuPack().Length);
            Assert.IsTrue(names.Length <= 4 * DynamicsReferenceTable.GpuFloat4);
            float[] pack = DynamicsReferenceTable.Earth.GpuPack();
            for (int i = 0; i < names.Length; i++) Assert.AreEqual((float)DynamicsReferenceTable.Earth.GpuValue(names[i]), pack[i], names[i]);
            foreach (string f in new[] { "RdfSkeleton.cginc", "I1Regime.cginc", "RdfTraceCommon.cginc",
                         "ReDefinitionAtmospheresRdfGrid.compute", "ReDefinitionAtmospheresRegime.compute" })
            {
                string text = File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", f));
                foreach (Match m in Regex.Matches(text, @"#define\s+SR_(\w+)\s+(-?[0-9.]+)\s*$", RegexOptions.Multiline))
                    Assert.AreEqual("BalanceCells", m.Groups[1].Value, f + ": SR_" + m.Groups[1].Value + " is still a numeric define");
            }
        }

        // GEN-1 item 1 (GENERATOR-DESIGN 5.1 REV 5, D-GF-64): the warm-conveyor masks' and the line trough's shader literals equal the C#
        // constants, the band constant travels in _RdfDyn, R_j sits in the header's free float4, and both GPU copies (RdfSkeleton.cginc SkelEval,
        // I1Regime.cginc SkelRegime) call the shared mask and trough functions
        [TestMethod]
        public void TheWarmConveyorShaderLiteralsEqualTheCpuConstants()
        {
            string dir = Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders");
            string sk = File.ReadAllText(Path.Combine(dir, "RdfSkeleton.cginc"));
            string reg = File.ReadAllText(Path.Combine(dir, "I1Regime.cginc"));
            Func<string, double> def = name =>
            {
                Match m = Regex.Match(sk, @"#define\s+" + name + @"\s+(-?[0-9.]+)\s*$", RegexOptions.Multiline);
                Assert.IsTrue(m.Success, name + " missing");
                return double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            };
            Assert.AreEqual(CycloneTemplates.WcbPlateauInL, def("SK_WcbPlateauInL"), 0.0, "plateau start");
            Assert.AreEqual(CycloneTemplates.WcbPlateauOutL, def("SK_WcbPlateauOutL"), 0.0, "plateau end");
            Assert.AreEqual(CycloneTemplates.WcbCullTaper, def("SK_WcbCullTaper"), 0.0, "cull taper");
            Assert.AreEqual(CycloneTemplates.LineTroughPAmp, def("SK_LineTroughPAmp"), 0.0, "line trough amplitude");
            // GENERATOR-DESIGN 5.1 (F): the band's high-level top floor; > z_H, so the high level's window is 1 along the whole band
            Assert.AreEqual(CycloneTemplates.HighBandTopFloor, def("SK_HighBandTopFloor"), 0.0, "high-level band top floor");
            Assert.IsTrue(CycloneTemplates.HighBandTopFloor > DynamicsReferenceTable.Earth.WHeightRefM(2) / DynamicsReferenceTable.Earth.TroposphereE,
                "the floor lies above z_H");
            Assert.AreEqual(1.0, CycloneTemplates.PostFrontalRidgeShare, 0.0, "the product keeps the post-frontal ridge (fallback only by REDEF_GEN1_RIDGE_FALLBACK)");
            Assert.AreEqual((float)CycloneTemplates.PostFrontalRidgeShare, RdfPack.Body(Kerbin().Body)[28], 0f, "ridge share in the body constants");
            Assert.AreEqual(RdfPackLayout.SubRFloat, def("RDF_SubRFloat"), 0.0, "R_j header float");
            // GENERATOR-DESIGN 5.1 (C), rev 7: the template's own compensation in its floats 40-41 (the 0.6 mask guard is gone)
            Assert.AreEqual(RdfPackLayout.CompFloat, def("RDF_CompFloat"), 0.0, "compensation template float");
            Assert.IsTrue(RdfPackLayout.CompFloat >= 40 && RdfPackLayout.CompFloat + 2 <= RdfPackLayout.TemplateStride * 4, "the compensation inside the template");
            Assert.IsTrue(RdfPackLayout.SubRFloat >= RdfPackLayout.BalanceFloat + 3 * RdfPackLayout.BalanceLevelFloats
                          && RdfPackLayout.SubRFloat + SkeletonLayout.BalanceCells <= RdfPackLayout.Header * 4, "R_j inside the free header floats");
            Assert.AreEqual(0.050, DynamicsReferenceTable.Earth.WBandE, 0.0, "WBandE (D-GF-64)");
            Assert.IsTrue(Array.IndexOf(DynamicsReferenceTable.GpuNames, "WBandE") >= 0, "WBandE travels in _RdfDyn");
            foreach (string text in new[] { sk, reg })
            {
                string code = Regex.Replace(Regex.Replace(text, @"/\*.*?\*/", " ", RegexOptions.Singleline), @"//[^\n]*", " ");
                Assert.IsTrue(Regex.IsMatch(code, @"RdfWcbMask\(rho, n, dc, L, Cq\.x, fade, wc, ds, minW, ms\);"), "mask call (M_s only, rev 7)");
                Assert.IsFalse(Regex.IsMatch(code, @"\bmb\b"), "no balance mask M_b left (rev 7)");
                Assert.IsTrue(Regex.IsMatch(code, @"RdfLineTrough\(xs,\s*y,.*SK_LineTroughPAmp \* pAmp \* fade"), "line trough call");
                Assert.IsTrue(code.Contains("SR_WBandE"), "band constant");
                Assert.IsTrue(Regex.IsMatch(code, @"m == 2 \? max\(tBand, SK_HighBandTopFloor\) : tBand;")
                              || Regex.IsMatch(code, @"if \(m == 2\) tBand = max\(tBand, SK_HighBandTopFloor\);"), "the band's high-level top floor (5.1 (F))");
                Assert.IsTrue(code.Contains("if (RDF_B(28) > 0.0) RdfBump(xs, y, bx, by, 0.6 * L, 0.4 * pAmp * RDF_B(28), gx, gy, lap);"),
                    "the post-frontal ridge reads its share from the body constants (test-only ridge fallback, 5.1 (D))");
                Assert.IsTrue(code.Contains("RDF_SubRFloat"), "R_j read");
                Assert.IsFalse(code.Contains("RDF_MaskKFloat") || Regex.IsMatch(code, @"ms \*= mk;"), "no mask guard (rev 7)");
                Assert.IsTrue(code.Contains("_RdfSlots[p + RDF_CompFloat / 4]") && !Regex.IsMatch(code, @"_RdfSlots\[p \+ 10\]")
                              && code.Contains("RdfCompShape(x, y, rho, n, L, wc, dsAx, dsAy, hs, minW)"),
                    "the template's own compensation read through RDF_CompFloat and shaped (5.1 (C))");
                // rev 7b: the orographic lift uses the one level-1 wind (the D-GF-76 wind without the line trough is gone)
                Assert.IsFalse(code.Contains("gTr1") || code.Contains("tgx"), "no second level-1 wind for the orographic lift");
                // the envelope ring's exp runs only at level 0 (it is dropped at the mid / high levels, 5.1 (C))
                Assert.IsFalse(Regex.IsMatch(code, @"\(m == 0 \? envRing : 0\.0\) \* exp"), "no ring exp multiplied by 0 at the mid / high levels");
                // GEN1-ITEM1-CHECK F2: the masked shader formulas themselves (no GPU parity runs in the suite)
                // rev 7: the cell-wide remainder by the raw w's descent weight alone (no mask factor)
                Assert.IsTrue(Regex.IsMatch(code, @"comp \* \(1\.0 - RdfSmooth\(0\.0, SR_BalanceAscentE \* WF, w\)\);"), "the comp factor without a mask (rev 7)");
                Assert.IsTrue(Regex.IsMatch(code, @"ms \*= cw\.x \+ cw\.w;"), "the mask x X(lat) = c0 + c3 (rev 7b)");
                Assert.IsTrue(Regex.IsMatch(code, @"\(SR_WDryE \* desc \+ [A-Za-z0-9 ?:=()]+\) \* \(1\.0 - ms\)"), "the dry slot and the templates' own compensation x (1 - ms)");
                Assert.IsTrue(Regex.IsMatch(code, @"SR_WSubE \* sub \* \(1\.0 - ms\) \* \(1\.0 \+ subR\)"), "the subtropical line (1 - ms)(1 + subR)");
                Assert.IsTrue(Regex.IsMatch(code, @"SR_WHighE \* Bq\.z \* wgt \* \(1\.0 - ms\) \* \(1\.0 \+ Bq\.w\)"), "the high line (1 + R_h)");
                Assert.IsTrue(Regex.IsMatch(code, @"max\(SR_WFrontE \* asc(\[m\])?, SR_WBandE \* bandA(\[m\])?\)"), "the band line max(front, band)");
                // no copy keeps the old unmasked mid / high subsidence line
                Assert.IsFalse(Regex.IsMatch(code, @"\(m == 0 \? 0\.5 : 1\.0\) \* SR_WSubE"), "unmasked subtropical line left");
                Assert.IsFalse(Regex.IsMatch(code, @"\(m == 0 \? 0\.5 : 1\.0\) \* SR_WHighE"), "unmasked high line left");
            }
        }

        // ================================================================ the arcs (RDF-COST-PARITY-ANALYSIS C.3 / C.6, RDF-ANALYSIS-CHECK C4)

        // THE SHADER LINT: fxc lowers asin / acos / atan / atan2 inline into low-order polynomials (A&S 4.4.45 / 4.4.47; 41 m / 7 m on Kerbin),
        // which broke the GPU parity; every arc of the RDF shaders must be RdfAtan2 (the arrival comes from the CPU's _RdfArrival). Comments
        // are stripped first.
        [TestMethod]
        public void TheRdfShadersCallNoBareArcIntrinsic()
        {
            int calls = 0;
            foreach (string file in new[] { "RdfSkeleton.cginc", "RdfTraceCommon.cginc", "ReDefinitionAtmospheresRdfGrid.compute" })
            {
                string text = File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", file));
                string code = Regex.Replace(Regex.Replace(text, @"/\*.*?\*/", " ", RegexOptions.Singleline), @"//[^\n]*", " ");
                var bare = Regex.Matches(code, @"\b(asin|acos|atan|atan2)\s*\(").Cast<Match>().Select(m => m.Value).ToArray();
                Assert.AreEqual(0, bare.Length, file + ": bare arc intrinsic(s) " + string.Join(", ", bare));
                calls += Regex.Matches(code, @"\bRdfAtan2\s*\(").Count;
            }
            Console.WriteLine("RdfAtan2 call sites (incl. its definition) in the RDF shaders: " + calls);
            Assert.IsTrue(calls >= 15, "the arcs go through RdfAtan2");
        }

        // the kernel's arc (Fm.Atan2 = RdfAtan2) against the double arc: max |error| over 2 M random and edge arguments [CLAUDE bar: 4e-7 rad =
        // 0.24 m on Kerbin, about 3 float ulps at pi; fxc's own atan2 is 1.2e-5 rad]
        [TestMethod]
        public void TheAccurateAtan2MeetsTheDoubleArc()
        {
            var rng = new Random(4447);
            double max = 0.0, maxRel = 0.0;
            float wy = 0f, wx = 0f;
            var edge = new[] { 0f, 1f, -1f, 1e-30f, -1e-30f, 0.414213562f, 0.4142136f, 2.4142137f, 1e7f, -1e7f, 3.4e38f };
            int n = 0;
            for (int k = 0; k < 2000000 + edge.Length * edge.Length; k++)
            {
                float y, x;
                if (k < edge.Length * edge.Length)
                {
                    y = edge[k / edge.Length];
                    x = edge[k % edge.Length];
                    if (y == 0f && x == 0f) continue;
                }
                else
                {
                    // magnitudes over 1e-6 .. 1e6, both signs, and near-equal pairs
                    y = (float)((rng.NextDouble() * 2.0 - 1.0) * Math.Pow(10.0, rng.NextDouble() * 12.0 - 6.0));
                    x = k % 3 == 0 ? y * (float)(1.0 + (rng.NextDouble() - 0.5) * 1e-3) : (float)((rng.NextDouble() * 2.0 - 1.0) * Math.Pow(10.0, rng.NextDouble() * 12.0 - 6.0));
                }
                double exact = Math.Atan2(y, x), got = Fm.Atan2(y, x);
                double e = Math.Abs(got - exact);
                if (e > max)
                {
                    max = e;
                    wy = y;
                    wx = x;
                }
                if (Math.Abs(exact) > 1e-30) maxRel = Math.Max(maxRel, e / Math.Abs(exact));
                n++;
            }
            Console.WriteLine("Fm.Atan2 (= RdfAtan2) vs Math.Atan2 over " + n + " arguments: max |error| " + max.ToString("0.00E0", CultureInfo.InvariantCulture) + " rad ("
                              + (max * KerbinRadius).ToString("0.000", CultureInfo.InvariantCulture) + " m on Kerbin) at (" + wy.ToString("R", CultureInfo.InvariantCulture) + ", "
                              + wx.ToString("R", CultureInfo.InvariantCulture) + "); max relative " + maxRel.ToString("0.00E0", CultureInfo.InvariantCulture));
            Assert.IsTrue(max <= 4e-7, "max |error| " + max);
        }

        // ================================================================ packing and the float twin of the GPU

        internal static float[] PackKeyframe(Skeleton s, RdfSchedule sch, double keyUt, out int maxT, out int maxH, out int maxC, out int maxM, out bool overflow)
        {
            var slots = new float[RdfPackLayout.SlotCount * RdfPackLayout.SlotFloats];
            long key = WeatherLattice.Reference.PackIndexOf(keyUt);
            maxT = maxH = maxC = maxM = 0;
            overflow = false;
            foreach (int off in sch.Offsets())
            {
                int slot = RdfPackLayout.SlotOf(key - off);
                SkeletonSnapshot snap = s.At((key - off) * WeatherLattice.Reference.PackSeconds);
                if (!RdfPack.PackSnapshot(s.Body, snap, slots, slot * RdfPackLayout.SlotFloats)) overflow = true;
                int o = slot * RdfPackLayout.SlotFloats;
                maxT = Math.Max(maxT, (int)slots[o + 1]);
                maxH = Math.Max(maxH, (int)slots[o + 2]);
                maxC = Math.Max(maxC, (int)slots[o + 3]);
                maxM = Math.Max(maxM, (int)slots[o + 4]);
            }
            return slots;
        }

        [TestMethod]
        public void TheFloatTwinOfTheGpuSkeletonMatchesTheSkeleton()
        {
            Skeleton s = Kerbin();
            float[] bc = RdfPack.Body(s.Body);
            var rng = new Random(19);
            var sample = new SkeletonSample();
            var slot = new float[RdfPackLayout.SlotFloats];
            double maxWind = 0.0, maxW = 0.0, maxZeta = 0.0, sumWind = 0.0;
            int n = 0, overflows = 0, maxM = 0;
            foreach (double ut in KeyUts(40, 7))
            {
                SkeletonSnapshot snap = s.At(ut);
                if (!RdfPack.PackSnapshot(s.Body, snap, slot, 0)) overflows++;
                maxM = Math.Max(maxM, (int)slot[4]);
                // points: every system centre (where the gradients are largest) and random places
                var pts = new List<double[]>();
                foreach (SkeletonSystem y in snap.Systems) pts.Add(new[] { y.LatRad + 0.002 * (rng.NextDouble() - 0.5), y.LonRad + 0.002 * (rng.NextDouble() - 0.5) });
                for (int i = 0; i < 200; i++) pts.Add(new[] { Math.Asin(2.0 * rng.NextDouble() - 1.0), Math.PI * (2.0 * rng.NextDouble() - 1.0) });
                foreach (double[] p in pts)
                {
                    s.Sample(snap, p[0], p[1], sample);
                    for (int m = 0; m < 3; m++)
                    {
                        double e, nn, w;
                        SkeletonRdfField.LevelValues(sample, m, out e, out nn, out w);
                        double zeta = (Math.Abs(sample.ZetaGeoE) + Math.Abs(sample.ZetaTcE)) * s.Body.St;
                        float fe, fn, fw, fz;
                        PackedSkeleton.Eval(slot, 0, bc, s.Body.Ref, s.Body.Wind.GpuPack(), (float)p[0], (float)p[1], m, 0f, (la, lo) => (float)s.Body.WaterAt(la, lo),
                            (la, lo) => (float)s.Body.HEffAt(la, lo), out fe, out fn, out fw, out fz);
                        double dw = Math.Sqrt((fe - e) * (fe - e) + (fn - nn) * (fn - nn));
                        maxWind = Math.Max(maxWind, dw);
                        sumWind += dw;
                        maxW = Math.Max(maxW, Math.Abs(fw - w));
                        maxZeta = Math.Max(maxZeta, Math.Abs(fz - zeta) / Math.Max(1e-6, zeta));
                        n++;
                    }
                }
            }
            Console.WriteLine("float twin vs double skeleton over " + n + " level samples: wind max " + maxWind.ToString("0.00000", CultureInfo.InvariantCulture)
                              + " m/s (mean " + (sumWind / n).ToString("0.0000000", CultureInfo.InvariantCulture) + "), w max "
                              + maxW.ToString("0.0000000", CultureInfo.InvariantCulture) + " m/s, |zeta| rel max (zeta > 1e-6) "
                              + maxZeta.ToString("0.00000", CultureInfo.InvariantCulture) + "; slot overflows " + overflows + "; max MCS per slot " + maxM);
            Assert.AreEqual(0, overflows, "no snapshot exceeds the slot caps");
            // bars [CLAUDE]: float rounding of the same operations; the binding bar is the RH parity below
            Assert.IsTrue(maxWind < 0.01, "wind");
            Assert.IsTrue(maxW < 1e-3, "w (TC eyewall w reaches 1.1 m/s: float rounding 2e-4)");
        }

        [TestMethod]
        public void TheSlotCapsHoldOver240KerbinDays()
        {
            Skeleton s = Kerbin();
            var slot = new float[RdfPackLayout.SlotFloats];
            int maxT = 0, maxH = 0, maxC = 0, maxM = 0, over = 0;
            foreach (double ut in KeyUts(240, 3))
            {
                if (!RdfPack.PackSnapshot(s.Body, s.At(ut), slot, 0)) over++;
                maxT = Math.Max(maxT, (int)slot[1]);
                maxH = Math.Max(maxH, (int)slot[2]);
                maxC = Math.Max(maxC, (int)slot[3]);
                maxM = Math.Max(maxM, (int)slot[4]);
            }
            Console.WriteLine("max per slot over 240 UTs: templates " + maxT + "/" + RdfPackLayout.TemplateCap + ", highs " + maxH + "/" + RdfPackLayout.HighCap
                              + ", TCs " + maxC + "/" + RdfPackLayout.TcCap + ", MCS " + maxM + "/" + RdfPackLayout.McsCap + "; overflows " + over);
            Assert.AreEqual(0, over);
        }

        // the double twin reads lattice UTs only: an off-lattice key UT is refused (P19 round 3). D-GF-38 (12-20): the float twin of the
        // analytic GPU trace and its parity bar went with the analytic kernel; the production float parity is GridRdfTests' (gridded twin).
        [TestMethod]
        public void AnOffLatticeKeyUtIsRefused()
        {
            Skeleton s = Kerbin();
            RdfSchedule sch = RdfSchedule.GridL0(s.Body.St);
            Assert.ThrowsException<ArgumentException>(() => new SkeletonRdfField(s, sch, KeyUts(1, 11)[0] + 100.0, false));
        }

        // ================================================================ the step criterion (P2-v4 4.1 / T2)

        // THE DONE BAR AS WRITTEN (S0-PLAN P19 "step-doubling error <= 0.25 texel"; P2-v4 4.1 / T2 "on 10 000 random arrivals per level";
        // D-P19-1: a MAXIMUM): every arrival of every level within 0.25 texel.
        // D-RDF-1 / D-RDF-3 (12-13): the production trace runs over the gridded skeleton; this test measured the ANALYTIC field, which stays
        // only as a test reference, so it is no longer the production criterion. REPLACED by the equivalent bar on the gridded field
        // (GridRdfTests.TheGriddedStepDoublingErrorIsWithinAQuarterTexelOn10000ArrivalsPerLevel: the same bar, sample, key UTs and
        // Richardson estimate). The method stays callable (P19RdfExplore uses StepDoubling); it is no longer in the suite.
        public void TheStepDoublingErrorIsWithinAQuarterTexelOn10000ArrivalsPerLevel()
        {
            int[] above;
            double[] max;
            bool ok = StepDoubling(10000, RdfReference.StepTolTexel, RdfReference.StepGate, 5, out above, out max);
            Assert.IsTrue(ok, "every arrival <= 0.25 texel; max per level " + string.Join(" / ", max.Select(v => v.ToString("0.000", CultureInfo.InvariantCulture))));
        }

        internal static bool StepDoubling(int perLevel, double tolTexel, double gate, int worst)
        {
            int[] above;
            double[] max;
            return StepDoubling(perLevel, tolTexel, gate, worst, out above, out max);
        }

        // The T2 step criterion: production (lattice schedule) against the halved schedule at exact UTs, perLevel arrivals per level in 8
        // keyframe groups; prints the error distribution, the worst arrivals and the cost; true when every arrival is within the bar.
        internal static bool StepDoubling(int perLevel, double tolTexel, double gate, int worst, out int[] above, out double[] maxOut)
        {
            above = new int[3];
            maxOut = new double[3];
            Skeleton s = Kerbin();
            RdfSchedule sch = RdfSchedule.GridL0(s.Body.St), half = sch.Halved();
            double texel = s.Body.GridL0TexelM;
            const int groups = 8;
            long evaluations = 0;
            var rng = new Random(4711);
            var err = new double[3][];
            var rhDiff = new double[3][];
            for (int m = 0; m < 3; m++)
            {
                err[m] = new double[perLevel];
                rhDiff[m] = new double[perLevel];
            }
            int substepped = 0;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            double[] uts = KeyUts(groups, 29);
            var where = new string[3][];
            for (int m = 0; m < 3; m++) where[m] = new string[perLevel];
            for (int g = 0; g < groups; g++)
            {
                var prod = new SkeletonRdfField(s, sch, uts[g], false);
                var refr = new SkeletonRdfField(s, half, uts[g], true);
                prod.Prepare();
                refr.Prepare();
                int per = perLevel / groups;
                int[] texels = Enumerable.Range(0, per).Select(i => rng.Next(L0Cube.Count)).ToArray();
                int gg = g;
                var sub = new int[per];
                var ev = new long[per];
                Parallel.For(0, per, i =>
                {
                    double lat, lon;
                    Arrival(texels[i], out lat, out lon);
                    for (int m = 0; m < 3; m++)
                    {
                        RdfResult a = RdfTrace.Trace(prod, sch, s.Body.Sv, s.Body.St, s.Body.RadiusM, lat, lon, m, null, tolTexel, gate);
                        RdfResult b = RdfTrace.Trace(refr, half, s.Body.Sv, s.Body.St, s.Body.RadiusM, lat, lon, m, null, tolTexel, gate);
                        ev[i] += a.Evaluations;
                        // RK2 is second order: the error of the production step is (4 / 3) of the difference to the halved run (Richardson)
                        err[m][gg * per + i] = 4.0 / 3.0 * Sphere.Distance(a.Origin, b.Origin, s.Body.RadiusM) / texel;
                        rhDiff[m][gg * per + i] = Math.Abs(a.Rh - b.Rh);
                        if (a.ExtraSubsteps > 0) sub[i]++;
                        double olat, olon;
                        Sphere.ToLatLon(a.Origin, out olat, out olon);
                        where[m][gg * per + i] = "arrival " + (lat * 180.0 / Math.PI).ToString("0.00", CultureInfo.InvariantCulture) + " / "
                                                 + (lon * 180.0 / Math.PI).ToString("0.00", CultureInfo.InvariantCulture) + " deg, origin "
                                                 + olat.ToString("0.00", CultureInfo.InvariantCulture) + " / " + olon.ToString("0.00", CultureInfo.InvariantCulture)
                                                 + ", key UT " + uts[gg] + ", extra substeps " + a.ExtraSubsteps + " / " + b.ExtraSubsteps;
                    }
                });
                substepped += sub.Count(x => x > 0);
                evaluations += ev.Sum();
            }
            bool pass = true;
            for (int m = 0; m < 3; m++)
            {
                double[] e = (double[])err[m].Clone();
                Array.Sort(e);
                double[] r = (double[])rhDiff[m].Clone();
                Array.Sort(r);
                Console.WriteLine("level " + m + ": step-doubling error (texels, Richardson 4/3) max " + e[e.Length - 1].ToString("0.0000", CultureInfo.InvariantCulture)
                                  + ", p99 " + e[(int)(0.99 * (e.Length - 1))].ToString("0.0000", CultureInfo.InvariantCulture) + ", median "
                                  + e[e.Length / 2].ToString("0.00000", CultureInfo.InvariantCulture) + "; arrival RH difference max "
                                  + r[r.Length - 1].ToString("0.0000", CultureInfo.InvariantCulture) + ", p99 " + r[(int)(0.99 * (r.Length - 1))].ToString("0.0000", CultureInfo.InvariantCulture));
                if (e[e.Length - 1] > RdfReference.StepDoublingBarTexels) pass = false;
                above[m] = err[m].Count(v => v > RdfReference.StepDoublingBarTexels);
                maxOut[m] = e[e.Length - 1];
                // the worst arrivals (where the error comes from)
                int[] order = Enumerable.Range(0, perLevel).OrderByDescending(k => err[m][k]).Take(worst).ToArray();
                foreach (int k in order)
                    Console.WriteLine("   " + err[m][k].ToString("0.000", CultureInfo.InvariantCulture) + " texel: " + where[m][k]);
                Console.WriteLine("   above the bar: " + err[m].Count(v => v > RdfReference.StepDoublingBarTexels) + " of " + perLevel);
            }
            Console.WriteLine("tol " + tolTexel.ToString("0.###", CultureInfo.InvariantCulture) + " texel, gate " + gate.ToString("0.###", CultureInfo.InvariantCulture)
                              + ": arrivals with substeps (any level) " + substepped
                              + "; production RK2 evaluations per trajectory " + ((double)evaluations / (3.0 * perLevel)).ToString("0.0", CultureInfo.InvariantCulture)
                              + " (no substeps: " + (2 * sch.Steps + 1) + "); " + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            return pass;
        }

        // ================================================================ physics sanity and purity

        [TestMethod]
        public void ArrivalHumidityIsBoundedAndPure()
        {
            Skeleton s = Kerbin();
            RdfSchedule sch = RdfSchedule.GridL0(s.Body.St);
            double keyUt = KeyUts(1, 5)[0];
            var f = new SkeletonRdfField(s, sch, keyUt, false);
            f.Prepare();
            var rng = new Random(3);
            int[] texels = Enumerable.Range(0, 300).Select(i => rng.Next(L0Cube.Count)).ToArray();
            var a = new RdfResult[texels.Length * 3];
            Parallel.For(0, texels.Length, i =>
            {
                double lat, lon;
                Arrival(texels[i], out lat, out lon);
                for (int m = 0; m < 3; m++) a[i * 3 + m] = RdfTrace.Trace(f, sch, s.Body.Sv, s.Body.St, s.Body.RadiusM, lat, lon, m);
            });
            var mean = new double[3];
            var sat = new int[3];
            for (int i = 0; i < a.Length; i++)
            {
                Assert.IsTrue(a[i].Rh >= 0.0 && a[i].Rh <= 1.0 + 1e-12, "RH in [0, 1]");
                mean[i % 3] += a[i].Rh / texels.Length;
                if (a[i].Rh > 0.95) sat[i % 3]++;
            }
            Console.WriteLine("mean RH low / mid / high " + string.Join(" / ", mean.Select(v => v.ToString("0.000", CultureInfo.InvariantCulture)))
                              + "; RH > 0.95: " + string.Join(" / ", sat) + " of " + texels.Length + "; evaluations per trajectory " + a[0].Evaluations);
            // purity: a fresh skeleton, the arrivals in reverse order, the same bits
            var s2 = new Skeleton(s.Body);
            var f2 = new SkeletonRdfField(s2, sch, keyUt, false);
            for (int i = texels.Length - 1; i >= 0; i -= 7)
            {
                double lat, lon;
                Arrival(texels[i], out lat, out lon);
                for (int m = 0; m < 3; m++)
                {
                    RdfResult b = RdfTrace.Trace(f2, sch, s.Body.Sv, s.Body.St, s.Body.RadiusM, lat, lon, m);
                    Assert.AreEqual(BitConverter.DoubleToInt64Bits(a[i * 3 + m].Rh), BitConverter.DoubleToInt64Bits(b.Rh), "bitwise RH");
                    Assert.AreEqual(BitConverter.DoubleToInt64Bits(a[i * 3 + m].Origin.X), BitConverter.DoubleToInt64Bits(b.Origin.X), "bitwise origin");
                }
            }
        }

        // ================================================================ the keyframe plan (600 s lattice, slices, readiness)

        private static TimeRecord Time(double ut, RateClass c, RateClass prefetch = RateClass.W, CutReason cut = CutReason.None)
        {
            return new TimeRecord { WeatherUt = ut, RateClass = c, PrefetchClass = c == RateClass.W ? prefetch : c, Cut = cut };
        }

        [TestMethod]
        public void TheKeyframePlanBuildsTheBracketInSlicesOnTheLattice()
        {
            var plan = new RdfKeyframePlan(WeatherLattice.Reference);
            double ut = 1e9 + 1234.5;
            int frames = 0;
            int bA, bB;
            double alpha;
            var seen = new HashSet<double>();
            int maxCount = 0;
            while (!plan.TryBracket(ut, out bA, out bB, out alpha))
            {
                RdfSliceWork w = plan.Update(Time(ut, RateClass.R0));
                Assert.IsTrue(w.Any);
                Assert.AreEqual(0.0, Math.IEEERemainder(w.KeyUt, WeatherLattice.Reference.KeyframeSeconds), "keyframes only on the 600 s lattice");
                seen.Add(w.KeyUt);
                maxCount = Math.Max(maxCount, w.Count);
                plan.Completed(w);
                frames++;
                Assert.IsTrue(frames < 1000);
            }
            Assert.AreEqual(2 * plan.Slices, frames, "the bracket after 2 x slices frames, never earlier (no partial keyframe)");
            Assert.AreEqual(Math.Floor(ut / 600.0) * 600.0, plan.KeyUt(bA));
            Assert.AreEqual(plan.KeyUt(bA) + 600.0, plan.KeyUt(bB));
            Assert.AreEqual((ut - plan.KeyUt(bA)) / 600.0, alpha, 1e-12);
            Assert.IsTrue(maxCount <= (L0Cube.Count + plan.Slices - 1) / plan.Slices);
            // the one ahead
            for (int i = 0; i < plan.Slices; i++) plan.Completed(plan.Update(Time(ut, RateClass.R0)));
            Assert.IsFalse(plan.Update(Time(ut, RateClass.R0)).Any, "all three held keyframes ready: nothing to do");
            // time moves into the next interval: the old one is freed, the ahead keyframe becomes the bracket's second
            double ut2 = ut + 600.0;
            Assert.IsTrue(plan.TryBracket(ut2, out bA, out bB, out alpha), "the next bracket is ready at once (built ahead)");
            // a class change to R1 keeps the keyframes at its lattice UTs (a class-Rn keyframe IS the base keyframe)
            double u1 = Math.Floor(ut2 / 1200.0) * 1200.0;
            plan.Update(Time(ut2, RateClass.R1));
            int kept = 0;
            for (int b = 0; b < RdfKeyframePlan.Held; b++) if (plan.State(b) == RdfKeyState.Ready && (plan.KeyUt(b) == u1 || plan.KeyUt(b) == u1 + 1200.0)) kept++;
            Assert.IsTrue(kept >= 1, "a ready keyframe on the coarser lattice is kept");
            // a cut drops everything
            plan.Update(Time(ut2, RateClass.R0, cut: CutReason.TimeJump));
            Assert.IsFalse(plan.TryBracket(ut2, out bA, out bB, out alpha));
            // W without a prefetch class builds nothing; with one, it builds that level
            Assert.IsFalse(plan.Update(Time(ut2, RateClass.W)).Any);
            Assert.IsTrue(plan.Update(Time(ut2, RateClass.W, RateClass.R2)).Any);
            // slices cover every texel once
            int total = 0;
            for (int i = 0; i < plan.Slices; i++)
            {
                int first, count;
                plan.SliceRange(i, out first, out count);
                Assert.AreEqual(total, first);
                total += count;
            }
            Assert.AreEqual(L0Cube.Count, total);
        }

        // ================================================================ u_p against P2's 4 m/s bound (D-P18-1 (4))

        [TestMethod]
        public void PatternVelocityAgainstTheFourMetrePerSecondBound()
        {
            Skeleton s = Kerbin();
            ClimatologicalSteering st = s.Catalogue.Steering;
            double max = 0.0, maxLat = 0.0, from = double.NaN, to = double.NaN;
            for (double d = 0.0; d <= 90.0; d += 0.25)
            {
                double e, n;
                st.AtLatitude(d * Math.PI / 180.0, out e, out n);
                double v = Math.Sqrt(e * e + n * n);
                if (v > max) { max = v; maxLat = d; }
                if (v > 4.0 && double.IsNaN(from)) from = d;
                if (v > 4.0) to = d;
            }
            Console.WriteLine("|u_p| = |steering| max " + max.ToString("0.00", CultureInfo.InvariantCulture) + " m/s at " + maxLat + " deg; above 4 m/s from "
                              + from + " to " + to + " deg");
            for (int n = 0; n < 4; n++)
            {
                double dk = WeatherLattice.Reference.KeyframeStep(n);
                Console.WriteLine("level " + n + ": max offset dk x |u_p| " + (dk * max / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " km (bound "
                                  + (dk * 4.0 / 1000.0).ToString("0.0", CultureInfo.InvariantCulture) + " km); a 4 m/s clamp would leave "
                                  + (Math.Max(0.0, max - 4.0) * dk / 2.0).ToString("0", CultureInfo.InvariantCulture) + " m = "
                                  + (Math.Max(0.0, max - 4.0) * dk / 2.0 / s.Body.GridL0TexelM).ToString("0.00", CultureInfo.InvariantCulture)
                                  + " texel position error at the interval's middle");
            }
            Assert.IsTrue(max > 4.0, "the steering exceeds P2's 4 m/s (D-P18-1 (4)): the report re-derives the bound");
        }
    }
}
