using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.Advection;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.Moisture;
using ReDefinition.Atmospheres.Regime;
using ReDefinition.Atmospheres.Skeleton;
using ReDefinition.Atmospheres.TimeBase;
using ReDefinition.Atmospheres.WeatherState;
using ReDefinition.Tests.Atmospheres.MoistureTests;
using P17I1LayoutTests = ReDefinition.Tests.Atmospheres.WeatherState.P17I1LayoutTests;
using Skel = ReDefinition.Atmospheres.Skeleton.Skeleton;

namespace ReDefinition.Tests.Atmospheres.RegimeTests
{
    // S0 P21 THE WARP TIER (engine-free parts): its grid, the moisture template shared with the cell list, the CPU frame (purity, the head
    // spirals' pack), the double twin, the HLSL twin's text, and Advect()'s map mode under W. The GPU cost, the kernel parity and the map
    // node build are the player's p21-t2.
    [TestClass]
    public class P21WarpTierTests
    {
        private static string Shader(string file)
        {
            return File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", file));
        }

        // the tier grid at n = 256 is grid L0 (the same texel centres, bit for bit), and every n covers the sphere in the same face-row order
        [TestMethod]
        public void TheTierGridAt256IsGridL0()
        {
            var rng = new Random(5);
            for (int s = 0; s < 2000; s++)
            {
                int i = rng.Next(L0Cube.Count);
                double a, b, c, d;
                L0Cube.LatLon(i, out a, out b);
                L0Cube.LatLonOnGrid(L0Cube.N, i, out c, out d);
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(a), BitConverter.DoubleToInt64Bits(c), "lat " + i);
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(b), BitConverter.DoubleToInt64Bits(d), "lon " + i);
            }
            CollectionAssert.AreEqual(RdfKeyframeGpu.ArrivalTable(), WarpTierGrid.LatLonTable(L0Cube.N));
            // n = 64: each coarse texel centre lies in the fine texel block it covers (the 4 x 4 block of the same face)
            for (int s = 0; s < 500; s++)
            {
                int i = rng.Next(WarpTierGrid.Count(64));
                double la, lo;
                L0Cube.LatLonOnGrid(64, i, out la, out lo);
                int face = i / (64 * 64), rest = i - face * 64 * 64, row = rest / 64, col = rest - row * 64;
                int fine = L0Cube.TexelAt(la, lo);
                int ff, fr, fc;
                L0Cube.Split(fine, out ff, out fr, out fc);
                Assert.AreEqual(face, ff, "face " + i);
                Assert.AreEqual(row, fr / 4, "row " + i);
                Assert.AreEqual(col, fc / 4, "col " + i);
            }
        }

        // ONE MOISTURE TEMPLATE for the cell list and the tier: SkeletonMoisture.Low / Mid are the cell list's former inline formulas, bit for bit
        [TestMethod]
        public void TheMoistureTemplateIsTheCellListsLaw()
        {
            var rng = new Random(9);
            for (int s = 0; s < 5000; s++)
            {
                double hE = rng.NextDouble() * 20000.0, water = rng.NextDouble() * 1.2 - 0.1, w = (rng.NextDouble() - 0.5) * 0.2, dry = rng.NextDouble() * 1.4 - 0.2;
                double low = RdfReference.ClimateRh(hE + RdfReference.LevelRefM(0), water, w);
                double mid = RdfReference.ClimateRh(Math.Max(RdfReference.LevelRefM(1), hE + RdfReference.LevelGroundClearE), water, w) * (1.0 - Math.Max(0.0, Math.Min(1.0, dry)));
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(low), BitConverter.DoubleToInt64Bits(SkeletonMoisture.Low(hE, water, w)));
                Assert.AreEqual(BitConverter.DoubleToInt64Bits(mid), BitConverter.DoubleToInt64Bits(SkeletonMoisture.Mid(hE, water, w, dry)));
                double high = SkeletonMoisture.High(hE, water, w, dry);
                Assert.IsTrue(high >= 0.0 && high <= RdfReference.RhClimMax, "high in range");
            }
        }

        // the tier's CPU frame is a pure function of the UT: frames built in another order and by another skeleton instance are equal bit for
        // bit (slot, heads, cells, rotating systems); the heads follow the slot's template order
        [TestMethod]
        public void TheTierFrameIsAPureFunctionOfTheUt()
        {
            Skel s0 = P19RdfTests.Kerbin();
            double ut = P19RdfTests.KeyUts(1, 61)[0] + 1234.5;
            var a = new WarpTierBuilder(new Skel(s0.Body));
            var fa = new WarpTierFrame();
            a.Build(ut, fa);
            var b = new WarpTierBuilder(new Skel(s0.Body));
            var scratch = new WarpTierFrame();
            foreach (double t in new[] { ut + 7200.0, ut - 3000.0, ut + 20833.0 }) b.Build(t, scratch);
            var fb = new WarpTierFrame();
            b.Build(ut, fb);
            CollectionAssert.AreEqual(fa.Slot, fb.Slot, "slot");
            CollectionAssert.AreEqual(fa.Heads, fb.Heads, "heads");
            Assert.AreEqual(fa.Cells, fb.Cells, "cells");
            Assert.AreEqual(fa.Rotating.Count, fb.Rotating.Count, "rotating");
            for (int i = 0; i < fa.Rotating.Count; i++) Assert.AreEqual(fa.Rotating[i].Id, fb.Rotating[i].Id);
            Assert.IsTrue(fa.Fits, "the snapshot fits the slot caps");
            // the heads: one per packed template, K / Phi0 / PhiMax of the snapshot's valid templates in order
            SkeletonSnapshot snap = new Skel(s0.Body).At(ut);
            var valid = snap.Templates.Where(t => t.Valid).Take(RdfPackLayout.TemplateCap).ToArray();
            Assert.AreEqual(valid.Length, (int)fa.Slot[1], "the slot's template count");
            Assert.IsTrue(valid.Length > 0, "Kerbin has cyclones at the UT");
            for (int i = 0; i < valid.Length; i++)
            {
                Assert.AreEqual((float)valid[i].K, fa.Heads[4 * i]);
                Assert.AreEqual((float)valid[i].Phi0, fa.Heads[4 * i + 1]);
                Assert.AreEqual((float)valid[i].PhiMax, fa.Heads[4 * i + 2]);
            }
            for (int i = valid.Length; i < RdfPackLayout.TemplateCap; i++) Assert.AreEqual(0f, fa.Heads[4 * i + 2]);
            Assert.IsTrue(fa.Rotating.Count > 0, "cyclones for Advect's rigid frames");
            Assert.IsTrue(fa.TotalMs > 0.0);
        }

        // the double twin: the tier's RH is the template on the warp tier's skeleton sample (Skeleton.Sample warpTier); the diagnosis is the
        // full classes' RegimeDiagnosis (the same call; its amounts stay in [0, 1])
        [TestMethod]
        public void TheTierTexelIsTheFullDiagnosisOnTheTemplateRh()
        {
            Skel sk = P19RdfTests.Kerbin();
            double ut = P19RdfTests.KeyUts(1, 62)[0];
            SkeletonSnapshot snap = sk.At(ut);
            var rng = new Random(3);
            var sc = new SkeletonSample();
            var sc2 = new SkeletonSample();
            for (int s = 0; s < 64; s++)
            {
                double lat = Math.Asin(2.0 * rng.NextDouble() - 1.0), lon = Math.PI * (2.0 * rng.NextDouble() - 1.0);
                var o = new I1Record();
                WarpTierTexel.Diagnose(sk, snap, lat, lon, sc, o, 3000.0);
                sk.Sample(snap, lat, lon, sc2, true);
                double hE = Math.Max(0.0, sk.Body.HEffAt(lat, lon) * sk.Body.Sv), water = sk.Body.WaterAt(lat, lon), wf = sk.Body.WFactor;
                double rl = SkeletonMoisture.Low(hE, water, sc2.W[0] / wf), rm = SkeletonMoisture.Mid(hE, water, sc2.W[1] / wf, sc2.DryMid);
                double rh = SkeletonMoisture.High(hE, water, sc2.W[2] / wf, sc2.DryHigh);
                Assert.AreEqual((float)Math.Max(0.0, Math.Min(1.0, rl)), o["rh_low"], 1e-6, "rh low");
                Assert.AreEqual((float)Math.Max(0.0, Math.Min(1.0, rm)), o["rh_mid"], 1e-6, "rh mid");
                Assert.AreEqual((float)Math.Max(0.0, Math.Min(1.0, rh)), o["rh_high"], 1e-6, "rh high");
                for (int g = 0; g < I1Layout.Genera; g++) Assert.IsTrue(o.Amount[g] >= 0f && o.Amount[g] <= 1f, "amount " + g);
                Assert.IsFalse(float.IsNaN(o["total_cover"]));
            }
        }

        // the HLSL twin's text: the tier kernel exists, reads the head spirals only in the warp branch, the moisture template uses the RDF's
        // own start value; no bare arc in the new shader
        [TestMethod]
        public void TheTierKernelAndTheMapKernelAreTheTwinsText()
        {
            string comp = Shader("ReDefinitionAtmospheresRegime.compute"), inc = Shader("I1Regime.cginc"), map = Shader("ReDefinitionAtmospheresAdvectMap.compute");
            StringAssert.Contains(comp, "#pragma kernel WarpTierI1");
            StringAssert.Contains(comp, "SkelRegime(0, pv, lat, lon, false)");
            StringAssert.Contains(comp, "SkelRegime(0, pv, lat, lon, true)");
            StringAssert.Contains(comp, "RdfClimateRh(hE + RdfLevelRef(0), water, wL)");
            StringAssert.Contains(inc, "if (warpTier)");
            StringAssert.Contains(inc, "_RegTierHeads[i]");
            StringAssert.Contains(map, "#pragma kernel AdvectMapNodes");
            string code = Regex.Replace(Regex.Replace(map, @"/\*.*?\*/", " ", RegexOptions.Singleline), @"//[^\n]*", " ");
            Assert.AreEqual(0, Regex.Matches(code, @"\b(asin|acos|atan|atan2)\s*\(").Count, "a bare arc intrinsic");
            Assert.AreEqual(AdvectMap.Snapshots, 8, "the map kernel's snapshot count is the host's argument");
        }

        // FEEDING ADVECT()'S MAP MODE: a map group's phase in class W integrates the skeleton steering wind (G-OBJ's wind), in R0-R3 the group's
        // band wind; the two are different maps of the same phase number, and the camera point follows the same wind
        [TestMethod]
        public void UnderTheWarpTierTheMapFollowsTheSkeletonSteeringWind()
        {
            const double r = 600000.0;
            var band = new UniformBandWind(10.0, 0.0, r);
            var steer = new UniformBandWind(0.0, 5.0, r);
            var adv = new Advect(1UL, 1, r, band, band, steer);
            double ut = 1.0e7 + 100.0;
            AdvectPhase w0, w1, f0, f1;
            adv.Phases(AdvectGroup.Cu, ut, RateClass.W, 1000.0, out w0, out w1);
            adv.Phases(AdvectGroup.Cu, ut, RateClass.R3, 600.0, out f0, out f1);
            Assert.IsTrue(w0.Warp && !f0.Warp);
            Assert.AreEqual(w0.Number, f0.Number, "stretch 0 at 1 000x: the same phase lattice");
            Assert.AreSame(steer, adv.WindOf(w0));
            Assert.AreSame(band, adv.WindOf(f0));
            AdvectMap mw = adv.Map(w0), mf = adv.Map(f0);
            Assert.AreNotSame(mw, mf);
            Vec3d x0 = Sphere.FromLatLon(1.0, 20.0);
            double e, n;
            Sphere.ToEastNorth(x0, Sphere.Log(x0, mw.Forward(x0, ut), r), out e, out n);
            Assert.IsTrue(Math.Abs(e) < 1e-3 * Math.Abs(n) && n > 0.0, "W: northward (the steering wind)");
            Sphere.ToEastNorth(x0, Sphere.Log(x0, mf.Forward(x0, ut), r), out e, out n);
            Assert.IsTrue(Math.Abs(n) < 1e-3 * Math.Abs(e) && e > 0.0, "R3: eastward (the band wind)");
            Assert.AreSame(band, adv.WindOf(AdvectPhase.At(AdvectGroup.F8, 0, ut, 0, true)), "G-F8 keeps its camera-height wind in any class");
        }
    }
}
