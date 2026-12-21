using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using P17I1LayoutTests = ReDefinition.Tests.Atmospheres.WeatherState.P17I1LayoutTests;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P20b THE REGIME DIAGNOSIS' HLSL TWIN (I1Regime.cginc, ReDefinitionAtmospheresRegime.compute): its constants, its arcs, its I1 layout
    // use, the slice sequence of the pass and the keyframe snapshot the pass reads. The GPU parity in count form (D-RDF-3 (b)) and the
    // column rule's GPU row (gate G4) are the player's p20b-i1-parity.
    [TestClass]
    public class P20bRegimeGpuTests
    {
        private static string Shader(string file)
        {
            return File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", file));
        }

        // every REG_<name> define equals RegimeReference.<name> (the genus indices REG_Ci .. REG_Cb equal RegimeDiagnosis.Ci .. Cb); every
        // const of RegimeReference has its define
        [TestMethod]
        public void TheRegimeDefinesEqualTheCpuConstants()
        {
            string text = Shader("I1Regime.cginc");
            var d = new Dictionary<string, double>();
            foreach (Match m in Regex.Matches(text, @"#define\s+REG_(\w+)\s+(-?[0-9.]+(?:e-?[0-9]+)?)\s*$", RegexOptions.Multiline))
                d[m.Groups[1].Value] = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            int n = 0;
            foreach (var kv in d)
            {
                if (kv.Key == "HALVES" || kv.Key == "BYTES") continue;
                FieldInfo f = typeof(RegimeReference).GetField(kv.Key, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (f == null) f = typeof(RegimeDiagnosis).GetField(kv.Key, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                Assert.IsNotNull(f, "REG_" + kv.Key + " has no C# constant");
                double cpu = Convert.ToDouble(f.GetValue(null), CultureInfo.InvariantCulture);
                Assert.AreEqual(cpu, kv.Value, 1e-12 * Math.Max(1.0, Math.Abs(cpu)), "REG_" + kv.Key);
                n++;
            }
            foreach (FieldInfo f in typeof(RegimeReference).GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public))
                if (f.IsLiteral) Assert.IsTrue(d.ContainsKey(f.Name), "RegimeReference." + f.Name + " has no REG_ define");
            Assert.AreEqual(I1Layout.HalfScalars.Length, (int)d["HALVES"]);
            Assert.AreEqual(I1Layout.ByteScalars.Length, (int)d["BYTES"]);
            Console.WriteLine(n + " REG_ defines equal their C# constants");
        }

        // the twin's tables (tau per genus, Gauss-Legendre nodes) equal the reference's
        [TestMethod]
        public void TheRegimeTablesEqualTheReference()
        {
            string text = Shader("I1Regime.cginc");
            Match tau = Regex.Match(text, @"void RegTauLandOcean\(int g, out float land, out float ocean\)\s*\{(.*?)\n\}", RegexOptions.Singleline);
            Assert.IsTrue(tau.Success);
            var pairs = Regex.Matches(tau.Groups[1].Value, @"land = ([0-9.]+); ocean = ([0-9.]+);").Cast<Match>()
                .Select(m => new[] { double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) }).ToArray();
            // the HLSL branches: g <= 2, g <= 4, 5, 6, 7, 8, else (9)
            int[] first = { 0, 3, 5, 6, 7, 8, 9 };
            Assert.AreEqual(first.Length, pairs.Length);
            for (int g = 0; g < 10; g++)
            {
                int k = Array.FindLastIndex(first, f => f <= g);
                double l, o;
                RegimeReference.TauLandOcean(g, out l, out o);
                Assert.AreEqual(l, pairs[k][0], "tau land genus " + g);
                Assert.AreEqual(o, pairs[k][1], "tau ocean genus " + g);
            }
            // P21C: the climatological humidity tables of the RDF include (RdfTraceCommon.cginc) equal ClimateTable entry by entry
            string common = Shader("RdfTraceCommon.cginc");
            foreach (var arr in new[]
                     {
                         new KeyValuePair<string, double[]>("RDF_StartLevelHpa", ClimateTable.LevelHpa), new KeyValuePair<string, double[]>("RDF_StartOcean", ClimateTable.StartOceanPct),
                         new KeyValuePair<string, double[]>("RDF_StartLand", ClimateTable.StartLandPct), new KeyValuePair<string, double[]>("RDF_SurfaceOcean", ClimateTable.SurfaceOceanPct),
                         new KeyValuePair<string, double[]>("RDF_SurfaceLand", ClimateTable.SurfaceLandPct),
                         new KeyValuePair<string, double[]>("RDF_ZiOcean", ClimateTable.ZiOceanM), new KeyValuePair<string, double[]>("RDF_ZiLand", ClimateTable.ZiLandM),
                         new KeyValuePair<string, double[]>("RDF_CoverB", ClimateTable.CoverBDerived),
                         // the warp tier's emulator calibration
                         new KeyValuePair<string, double[]>("RDF_TierOcean", ClimateTable.TierRhOcean),
                         new KeyValuePair<string, double[]>("RDF_TierLand", ClimateTable.TierRhLand),
                         // P21D: the trigger's spread and the Gauss-Legendre nodes
                         new KeyValuePair<string, double[]>("RDF_TriggerOcean", ClimateTable.TriggerOceanDerived),
                         new KeyValuePair<string, double[]>("RDF_TriggerLand", ClimateTable.TriggerLandDerived),
                         new KeyValuePair<string, double[]>("REG_GlX", RegimeReference.GlX), new KeyValuePair<string, double[]>("REG_GlW", RegimeReference.GlW),
                     })
            {
                Match m = Regex.Match(arr.Key.StartsWith("REG_") ? text : common, @"static const float " + arr.Key + @"\[(\d+)\] = \{([^}]*)\}");
                Assert.IsTrue(m.Success, arr.Key);
                double[] v = m.Groups[2].Value.Split(',').Select(s => double.Parse(s.Trim(), CultureInfo.InvariantCulture)).ToArray();
                Assert.AreEqual(arr.Value.Length, int.Parse(m.Groups[1].Value), arr.Key + " length");
                CollectionAssert.AreEqual(arr.Value, v, arr.Key);
            }
        }

        // D-GF-64 (3): the cover threshold is continuous and MONOTONE between neighbouring band nodes (never outside the two nodes it joins, no
        // overshoot), C1 (no step at a band edge), flat at the equator and the pole; the float twin equals the double reference; the HLSL
        // RdfCoverB is the same monotone Hermite (text), not the tables' Catmull-Rom weights
        [TestMethod]
        public void TheCoverThresholdIsMonotoneBetweenBandNodesInEveryTwin()
        {
            double[] t = ClimateTable.CoverBDerived;
            var ct = new ClimateTable();
            for (int cls = 0; cls < 3; cls++)
            {
                double prev = double.NaN, worstStep = 0.0;
                for (int k = -900; k <= 900; k++)
                {
                    double latDeg = k * 0.1, lat = latDeg * Math.PI / 180.0, b = ct.CoverB(lat, cls);
                    double x = Math.Max(0.0, Math.Min(8.0, Math.Abs(latDeg) / 10.0 - 0.5));
                    int i = (int)Math.Floor(x), j = Math.Min(8, i + 1);
                    double lo = Math.Min(t[cls * 9 + i], t[cls * 9 + j]), hi = Math.Max(t[cls * 9 + i], t[cls * 9 + j]);
                    Assert.IsTrue(b >= lo - 1e-12 && b <= hi + 1e-12, "class " + cls + " at " + latDeg + " deg: " + b + " outside its nodes " + lo + " .. " + hi);
                    Assert.AreEqual(b, ClimateTable.CoverBF((float)lat, cls), 2e-6, "float twin, class " + cls + " at " + latDeg + " deg");
                    if (!double.IsNaN(prev)) worstStep = Math.Max(worstStep, Math.Abs(b - prev));
                    prev = b;
                }
                // C1 with |m| <= 2 |secant|: per 0.1 deg at most 1.5 x 2 x the largest node difference / 100
                double maxD = Enumerable.Range(0, 8).Max(k => Math.Abs(t[cls * 9 + k + 1] - t[cls * 9 + k]));
                Assert.IsTrue(worstStep <= 0.03 * maxD + 1e-9, "class " + cls + ": a step " + worstStep + " per 0.1 deg");
                Assert.AreEqual(t[cls * 9], ct.CoverB(0.0, cls), 1e-12, "flat at the equator");
                Assert.AreEqual(t[cls * 9 + 8], ct.CoverB(Math.PI / 2.0, cls), 1e-12, "flat at the pole");
            }
            Match f = Regex.Match(Shader("RdfTraceCommon.cginc"), @"float RdfCoverB\(float lat, int cls\)\s*\{(.*?)\n\}", RegexOptions.Singleline);
            Assert.IsTrue(f.Success, "RdfCoverB");
            string body = Regex.Replace(f.Groups[1].Value, @"\s+", " ");
            Assert.IsFalse(body.Contains("RdfBandWeights"), "RdfCoverB must not use the Catmull-Rom band weights");
            foreach (string line in new[]
                     {
                         "float x = clamp(RdfReferenceLat(lat) * (180.0 / 3.14159265) / 10.0 - 0.5, -0.5, 8.5);",
                         "float v0 = RDF_CoverB[o + RdfMirrorBand(i - 1)], v1 = RDF_CoverB[o + RdfMirrorBand(i)], v2 = RDF_CoverB[o + RdfMirrorBand(i + 1)], v3 = RDF_CoverB[o + RdfMirrorBand(i + 2)];",
                         "float dm = v1 - v0, d0 = v2 - v1, dp = v3 - v2;",
                         "float m1 = dm * d0 > 0.0 ? 2.0 * dm * d0 / (dm + d0) : 0.0;",
                         "float m2 = d0 * dp > 0.0 ? 2.0 * d0 * dp / (d0 + dp) : 0.0;",
                         "return v1 * (2.0 * u3 - 3.0 * u2 + 1.0) + m1 * (u3 - 2.0 * u2 + u) + v2 * (-2.0 * u3 + 3.0 * u2) + m2 * (u3 - u2);",
                     })
                StringAssert.Contains(body, line);
        }

        // the shader lint of the RDF shaders (P19) for the regime pass: no bare arc; the I1 offsets it writes are I1Record.cginc's
        [TestMethod]
        public void TheRegimeShadersCallNoBareArcAndWriteTheI1Layout()
        {
            foreach (string file in new[] { "I1Regime.cginc", "ReDefinitionAtmospheresRegime.compute" })
            {
                string code = Regex.Replace(Regex.Replace(Shader(file), @"/\*.*?\*/", " ", RegexOptions.Singleline), @"//[^\n]*", " ");
                Assert.AreEqual(0, Regex.Matches(code, @"\b(asin|acos|atan|atan2)\s*\(").Count, file + ": a bare arc intrinsic");
            }
            string inc = Shader("I1Regime.cginc");
            foreach (string off in new[] { "I1_OFF_BASE", "I1_OFF_TOP", "I1_OFF_AMOUNT", "I1_OFF_TAU", "I1_OFF_H_EFF", "I1_OFF_TOTAL_COVER", "I1_STRIDE" })
                StringAssert.Contains(inc, off);
            // the half scalars start at h_eff and the byte scalars at total_cover, contiguous in I1Layout's order
            Assert.AreEqual(I1Layout.Fields["h_eff"].Offset + 2 * (I1Layout.HalfScalars.Length - 1), I1Layout.Fields["deformation"].Offset);
            Assert.AreEqual(I1Layout.Fields["total_cover"].Offset + I1Layout.ByteScalars.Length - 1, I1Layout.Fields["deformation_axis"].Offset);
            Assert.AreEqual(8, Array.IndexOf(I1Layout.ByteScalars, "cell_regime"), "the SNorm8 byte is index 8 in the twin");
            StringAssert.Contains(Shader("ReDefinitionAtmospheresRegime.compute"), "#pragma kernel RegimeI1");
            StringAssert.Contains(Shader("ReDefinitionAtmospheresRegime.compute"), "#include \"I1Regime.cginc\"");
            StringAssert.Contains(inc, "I1ColumnCover(o.amount, o.baseM, o.topM, lvBodyM)");
        }

        // the pass's slices cover every texel once, in order; a different keyframe restarts it; nothing before the pack
        [TestMethod]
        public void TheRegimeSlicesCoverEveryTexelOnce()
        {
            var s = new RegimeSliceSequence(1000, 7);
            int f, c;
            Assert.IsFalse(s.Next(out f, out c), "nothing before Begin");
            s.Begin(600.0, 1);
            int next = 0, slices = 0;
            while (s.Next(out f, out c))
            {
                Assert.AreEqual(next, f);
                next += c;
                s.Dispatched();
                slices++;
            }
            Assert.AreEqual(1000, next);
            Assert.AreEqual(7, slices);
            Assert.IsTrue(s.Complete);
            s.Begin(600.0, 1);
            Assert.IsTrue(s.Complete, "the same keyframe stays complete");
            s.Begin(1200.0, 2);
            Assert.IsFalse(s.Complete);
            Assert.IsFalse(s.PackUploaded, "a new keyframe needs its snapshot");
            Assert.IsTrue(s.Next(out f, out c) && f == 0);
        }

        // the regime pass reads the keyframe's OWN snapshot with its TCs (the raster's staging slot has the TC count stripped): the core keeps
        // the full slot of the key UT when the keyframe's newest raster uploads it, and builds it when asked
        [TestMethod]
        public void TheKeyPackIsTheKeyframesFullSnapshot()
        {
            Skel s = P19RdfTests.Kerbin();
            var core = new RdfGridHostCore(new RdfGridSequencer(RdfSchedule.GridL0(s.Body.St)), s, null);
            double key = P19RdfTests.KeyUts(1, 41)[0];
            var w = new RdfSliceWork { Any = true, Buffer = 0, KeyUt = key, Count = 1 };
            RdfGridStep st = core.Next(w);
            Assert.AreEqual(s.Body.Lattice.KeyIndex(key), st.RasterIndex, "the newest raster first");
            Assert.IsTrue(core.KeyPackReady(key), "copied at the newest raster's upload");
            var p = new RdfPackedSnapshot();
            RdfSnapshotWorker.Build(s, s.Body.Lattice.PackIndexOf(key), p);
            CollectionAssert.AreEqual(p.Data, core.KeyPackFloats, "the full slot, TC count kept");
            Assert.AreEqual(p.Data[3], core.KeyPackFloats[3]);
            Assert.AreEqual(p.Fits, core.KeyPackFits);
            // asked for another keyframe without a raster upload: built (no worker) and kept
            double other = key + 7200.0;
            Assert.IsTrue(core.KeyPackReady(other));
            RdfSnapshotWorker.Build(s, s.Body.Lattice.PackIndexOf(other), p);
            CollectionAssert.AreEqual(p.Data, core.KeyPackFloats);
        }
    }
}
