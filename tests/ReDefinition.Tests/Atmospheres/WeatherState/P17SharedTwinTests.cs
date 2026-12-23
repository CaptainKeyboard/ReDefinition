using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;
using ReDefinition.Atmospheres.WeatherState;

namespace ReDefinition.Tests.Atmospheres.WeatherState
{
    // S0 P17 THE SHARED TWINS (S0-PLAN P17 "twins of W(z), the vertical cover-overlap rule and terrain transform"; Done "twin parity <= 0.01
    // on those functions"). Each function's float twin (the HLSL's operations in the HLSL's order, I1Shared.cginc) against its double
    // reference over a sweep of its inputs, the largest difference printed; plus the functions' own properties (inverse, identity, the slab
    // bound containing every point, continuity). Units of the bar: metres (terrain transform), m/s (W(z)), cover (overlap rule). The GPU's own
    // numbers (HLSL on the device) are a player run's, not this test's (P17-REPORT).
    [TestClass]
    public class P17SharedTwinTests
    {
        private const double Bar = 0.01;

        private static string F(double v)
        {
            return v.ToString("0.000000", CultureInfo.InvariantCulture);
        }

        // ---------------------------------------------------------------- terrain transform

        [TestMethod]
        public void TheTerrainTransformsFloatTwinMatchesItsReferenceWithin001M()
        {
            // The inverse inside the band is (z_real - h_real) / s, s = 1 - Delta / H_b: its condition is 1 / s, so near the fold (s -> 0, the
            // band squashed into a sliver H_b s thick above the real ground) no float evaluation keeps 0.01 m (z_real itself carries half an
            // ulp, 2.4e-4 m at 4 km). The bar is judged where s >= SlopeMin (5 %); the worst over all s is printed with its s.
            const double SlopeMin = 0.05;
            var r = new Random(4242);
            double worstF = 0.0, worstI = 0.0, worstIAll = 0.0, worstIAllS = 0.0, worstRound = 0.0, worstBack = 0.0;
            int band = 0;
            for (int n = 0; n < 200000; n++)
            {
                float hEff = (float)(r.NextDouble() * 2200.0);
                float delta = (float)((r.NextDouble() - 0.3) * 3000.0);
                float hb = (float)(200.0 + r.NextDouble() * 1200.0);
                float zEff = (float)(hEff - 200.0 + r.NextDouble() * 4000.0);
                double fRef = TerrainTransform.ForwardRef(zEff, hEff, hEff + delta, hb);
                float f = TerrainTransform.Forward(zEff, hEff, delta, hb);
                worstF = Math.Max(worstF, Math.Abs(f - fRef));
                // air; half the draws inside the band [h_real, h_eff + H_b) where it exists
                double top = Math.Max(hEff + delta + 1.0, hEff + hb);
                float zReal = (float)(n % 2 == 0 ? hEff + delta + r.NextDouble() * (top - hEff - delta) : hEff + delta + r.NextDouble() * 4000.0);
                double iRef = TerrainTransform.InverseRef(zReal, hEff, hEff + delta, hb);
                float i = TerrainTransform.Inverse(zReal, hEff, delta, hb);
                double s = 1.0 - delta / (double)hb, e = Math.Abs(i - iRef);
                if (zReal < hEff + hb) band++;
                if (e > worstIAll)
                {
                    worstIAll = e;
                    worstIAllS = s;
                }
                if (s >= SlopeMin || !(zReal < hEff + hb)) worstI = Math.Max(worstI, e);
                // on air the inverse is the forward's inverse (the reference in double)
                worstRound = Math.Max(worstRound, Math.Abs(TerrainTransform.ForwardRef(iRef, hEff, hEff + delta, hb) - zReal));
                // P17-CHECK C5 THE BAR OVER ALL s (backward error): the FLOAT inverse carried back by the double forward lands on z_real
                // within 0.01 m (the real height is what decides density and rock)
                worstBack = Math.Max(worstBack, Math.Abs(TerrainTransform.ForwardRef(i, hEff, hEff + delta, hb) - zReal));
            }
            Console.WriteLine("terrain transform: forward |twin - ref| max " + F(worstF) + " m; inverse " + F(worstI) + " m (s >= " + SlopeMin +
                              "), over all s " + F(worstIAll) + " m at s " + F(worstIAllS) + "; band samples " + band + "; ref forward(inverse) - z " + F(worstRound) +
                              " m; BACKWARD ERROR over all s |ForwardRef(Inverse_float(z)) - z| " + F(worstBack) + " m");
            Assert.IsTrue(band > 50000, "the band is exercised");
            Assert.IsTrue(worstF <= Bar, "forward " + worstF);
            Assert.IsTrue(worstBack <= Bar, "backward error over all s " + worstBack);
            Assert.IsTrue(worstI <= Bar, "inverse (s >= 0.05, information beside the backward bar) " + worstI);
            Assert.IsTrue(worstRound <= 1e-6, "forward(inverse(z)) = z on air: " + worstRound);
        }

        // P2-v4 4.T's meaning: the ground maps to the real ground; from h_eff + H_b up heights keep their value; a sea texel (Delta 0) is
        // the identity, exact; below the real ground is rock; low clouds sit above the real ground where Delta < H_b (the slope 1 - Delta /
        // H_b > 0), and inside rock where Delta >= the clearance it leaves ("peaks stand through decks").
        [TestMethod]
        public void TheTerrainTransformDoesWhatP2v44TSays()
        {
            Assert.AreEqual(800.0, TerrainTransform.ForwardRef(300.0, 300.0, 800.0, 600.0), 1e-9, "h_eff -> h_real");
            Assert.AreEqual(1500.0, TerrainTransform.ForwardRef(1500.0, 300.0, 800.0, 600.0), 1e-9, "above h_eff + H_b: unchanged");
            Assert.AreEqual(600.0 + 500.0 * 0.5, TerrainTransform.ForwardRef(600.0, 300.0, 800.0, 600.0), 1e-9, "half way: half the relief");
            foreach (float z in new[] { 0f, 13.7f, 250f, 999.9f, 4321f })
                Assert.AreEqual(z, TerrainTransform.Inverse(z, 0f, 0f, 586f), "sea texel: exact identity at " + z);
            Assert.IsTrue(TerrainTransform.Rock(799f, 300f, 500f));
            Assert.IsFalse(TerrainTransform.Rock(800f, 300f, 500f));
            // the fold: Delta 900 > H_b 586 -> every effective height below h_eff + H_b maps into rock
            for (double z = 300.0; z < 886.0; z += 7.0)
                Assert.IsTrue(TerrainTransform.ForwardRef(z, 300.0, 1200.0, 586.0) <= 1200.0 + 1e-9, "fold inside rock at " + z);
        }

        // The clear distance's bound (TerrainTransform.SlabBound) holds every real height of the slab anywhere in a cell: random cells
        // (four texels) and bilinear points inside them, the slab's ends and interior.
        [TestMethod]
        public void TheSlabBoundHoldsEveryRealHeightOfTheSlabInTheCell()
        {
            var r = new Random(77);
            int checks = 0, materialChecks = 0;
            double widthSlab = 0.0, widthMaterial = 0.0;
            for (int n = 0; n < 20000; n++)
            {
                var d = new float[4];
                var h = new float[4];
                var dl = new float[4];
                for (int k = 0; k < 4; k++)
                {
                    d[k] = (float)(r.NextDouble() * 600.0 - 100.0);
                    h[k] = (float)(r.NextDouble() * 1500.0);
                    dl[k] = (float)((r.NextDouble() - 0.4) * 2500.0);
                }
                float hb = (float)(300.0 + r.NextDouble() * 900.0);
                float lo = (float)(r.NextDouble() * 400.0), hi = lo + (float)(r.NextDouble() * 600.0);
                float rLo, rHi, mLo, mHi;
                TerrainTransform.SlabBound(lo, hi, Min(d), Max(d), Min(h), Max(h), Min(dl), Max(dl), hb, out rLo, out rHi);
                var dh = new float[4];
                for (int k = 0; k < 4; k++) dh[k] = d[k] - h[k];
                TerrainTransform.MaterialBound(lo, hi, Min(d), Max(d), Min(h), Max(h), Min(dl), Max(dl), Min(dh), hb, out mLo, out mHi);
                for (int s = 0; s < 8; s++)
                {
                    double fx = r.NextDouble(), fy = r.NextDouble();
                    double dd = Bil(d, fx, fy), hh = Bil(h, fx, fy), dD = Bil(dl, fx, fy);
                    for (int q = 0; q <= 8; q++)
                    {
                        double zt = lo + (hi - lo) * q / 8.0;
                        double zr = TerrainTransform.ForwardRef(zt + dd, hh, hh + dD, hb);
                        Assert.IsTrue(zr >= rLo - 1e-3 && zr <= rHi + 1e-3, "slab point " + zr + " outside [" + rLo + ", " + rHi + "]");
                        checks++;
                        // P17 fix round: every MATERIAL point (not inside rock) inside the tighter material bound
                        // the points the field evaluates: not inside rock, and the inverse's own preimage (the identity above h_eff + H_b,
                        // or the band where its slope s > 0); with s <= 0 the part below the effective ground (d < 0) folds above the real
                        // ground, but Inverse never returns it (cloud material sits above h_eff)
                        double sl = 1.0 - dD / hb;
                        bool fieldPoint = zt + dd - hh >= hb || sl > 0.0;
                        if (fieldPoint && zr > hh + dD + 1e-6)
                        {
                            Assert.IsTrue(zr >= mLo - 1e-3 && zr <= mHi + 1e-3, "material point " + zr + " outside [" + mLo + ", " + mHi + "]");
                            materialChecks++;
                            widthSlab += rHi - rLo;
                            widthMaterial += mHi - mLo;
                        }
                    }
                }
            }
            Console.WriteLine("slab bound: " + checks + " points inside; material bound: " + materialChecks + " material points inside, mean width " +
                              F(widthMaterial / Math.Max(materialChecks, 1)) + " m against the slab bound's " + F(widthSlab / Math.Max(materialChecks, 1)) + " m");
            // identity: no widening at all
            float a, b;
            TerrainTransform.SlabBound(123.4f, 567.8f, 0f, 0f, 0f, 0f, 0f, 0f, 586f, out a, out b);
            Assert.AreEqual(123.4f, a);
            Assert.AreEqual(567.8f, b);
        }

        private static float Min(float[] a)
        {
            return Math.Min(Math.Min(a[0], a[1]), Math.Min(a[2], a[3]));
        }

        private static float Max(float[] a)
        {
            return Math.Max(Math.Max(a[0], a[1]), Math.Max(a[2], a[3]));
        }

        private static double Bil(float[] a, double fx, double fy)
        {
            return (1 - fy) * ((1 - fx) * a[0] + fx * a[1]) + fy * ((1 - fx) * a[2] + fx * a[3]);
        }

        // ---------------------------------------------------------------- W(z)

        [TestMethod]
        public void TheWindProfilesFloatTwinMatchesItsReferenceWithin001MPerS()
        {
            const double sv = 3.5;
            var zlD = new double[4];
            var zlF = new float[4];
            for (int k = 0; k < 4; k++)
            {
                zlD[k] = I1Layout.WindHeightsRefM[k] / sv;
                zlF[k] = (float)zlD[k];
            }
            var r = new Random(9);
            double worst = 0.0;
            for (int n = 0; n < 2000; n++)
            {
                var uD = new double[4];
                var vD = new double[4];
                var uF = new float[4];
                var vF = new float[4];
                for (int k = 0; k < 4; k++)
                {
                    uF[k] = (float)((r.NextDouble() - 0.5) * 40.0);
                    vF[k] = (float)((r.NextDouble() - 0.5) * 40.0);
                    uD[k] = uF[k];
                    vD[k] = vF[k];
                }
                double z0D = (n % 2 == 0 ? WindProfile.SeaRoughnessRefM : WindProfile.LandRoughnessRefM) / sv;
                float z0F = (float)z0D;
                for (int s = 0; s < 200; s++)
                {
                    double z = Math.Exp(Math.Log(1e-3) + r.NextDouble() * (Math.Log(4000.0) - Math.Log(1e-3)));
                    double ue, vn;
                    float uf, vf;
                    WindProfile.AtRef(z, zlD, uD, vD, z0D, out ue, out vn);
                    WindProfile.At((float)z, zlF, uF, vF, z0F, out uf, out vf);
                    worst = Math.Max(worst, Math.Max(Math.Abs(uf - ue), Math.Abs(vf - vn)));
                }
            }
            Console.WriteLine("W(z): |twin - ref| max " + F(worst) + " m/s");
            Assert.IsTrue(worst <= Bar, "W(z) " + worst);
        }

        // The profile's parts: 0 at the roughness length, the log law below level 0, continuous at every level, the direction turning between
        // levels 0 and 1, linear above level 1, level 3's wind above it.
        [TestMethod]
        public void TheWindProfileHasItsLogLayerTurningAndLinearShear()
        {
            double[] zl = { 10.0 / 3.5, 1000.0 / 3.5, 3000.0 / 3.5, 9000.0 / 3.5 };
            double[] u = { 3.0, 8.0, 12.0, 25.0 }, v = { 3.0, 0.0, 1.0, 2.0 };
            double z0 = 0.1 / 3.5, ue, vn;
            WindProfile.AtRef(z0, zl, u, v, z0, out ue, out vn);
            Assert.AreEqual(0.0, ue);
            WindProfile.AtRef(zl[0] / 2.0, zl, u, v, z0, out ue, out vn);
            Assert.AreEqual(3.0 * Math.Log(zl[0] / 2.0 / z0) / Math.Log(zl[0] / z0), ue, 1e-12, "log law");
            for (int k = 0; k < 4; k++)
            {
                double a, b, c, d;
                WindProfile.AtRef(zl[k] * (1 - 1e-9), zl, u, v, z0, out a, out b);
                WindProfile.AtRef(zl[k], zl, u, v, z0, out c, out d);
                Assert.AreEqual(c, a, 1e-6, "continuous at level " + k);
                Assert.AreEqual(u[k], c, 1e-12, "level " + k + " wind");
            }
            double a0 = Math.Atan2(3.0, 3.0), a1 = Math.Atan2(0.0, 8.0);
            WindProfile.AtRef(Math.Sqrt(zl[0] * zl[1]), zl, u, v, z0, out ue, out vn);
            double am = Math.Atan2(vn, ue);
            Assert.IsTrue(am < a0 && am > a1, "the direction turns between the surface and the BL top");
            WindProfile.AtRef(0.5 * (zl[1] + zl[2]), zl, u, v, z0, out ue, out vn);
            Assert.AreEqual(10.0, ue, 1e-9, "linear above level 1");
            WindProfile.AtRef(5000.0, zl, u, v, z0, out ue, out vn);
            Assert.AreEqual(25.0, ue);
        }

        // ---------------------------------------------------------------- overlap rule

        [TestMethod]
        public void TheOverlapRulesFloatTwinMatchesItsReferenceAndCoverUnion()
        {
            var r = new Random(31);
            double worst = 0.0, worstUnion = 0.0;
            const float lv = 2000f / 3.5f;
            for (int n = 0; n < 20000; n++)
            {
                var a = new float[10];
                var b = new float[10];
                var t = new float[10];
                var ad = new double[10];
                var bd = new double[10];
                var td = new double[10];
                var layers = new List<CoverLayer>();
                for (int g = 0; g < 10; g++)
                {
                    a[g] = r.Next(3) == 0 ? 0f : (float)r.NextDouble();
                    b[g] = (float)(r.NextDouble() * 3500.0);
                    t[g] = b[g] + (float)(r.NextDouble() * 1200.0);
                    if (n % 7 == 0 && g > 0) b[g] = b[g - 1];   // ties
                    ad[g] = a[g];
                    bd[g] = b[g];
                    td[g] = t[g];
                    if (a[g] > 0f) layers.Add(new CoverLayer(a[g], b[g], t[g]));
                }
                float f = OverlapRule.TotalCover(a, b, t, lv);
                double d = OverlapRule.TotalCoverRef(ad, bd, td, lv);
                worst = Math.Max(worst, Math.Abs(f - d));
                Assert.IsTrue(f >= 0f && f <= 1f);
                if (n % 7 != 0)
                    worstUnion = Math.Max(worstUnion, Math.Abs(f - CoverUnion.ExponentialRandom(layers, lv)));
            }
            Console.WriteLine("overlap rule: |twin - ref| max " + F(worst) + "; |twin - CoverUnion| max (distinct bases) " + F(worstUnion));
            Assert.IsTrue(worst <= Bar, "overlap " + worst);
            Assert.IsTrue(worstUnion <= 1e-6, "the stub's CoverUnion rule: " + worstUnion);
            // limits: touching layers overlap maximally; far apart layers combine randomly
            Assert.AreEqual(0.6, OverlapRule.TotalCoverRef(new[] { 0.4, 0.6 }, new[] { 0.0, 500.0 }, new[] { 500.0, 900.0 }, lv), 1e-12);
            Assert.AreEqual(1 - 0.6 * 0.4, OverlapRule.TotalCoverRef(new[] { 0.4, 0.6 }, new[] { 0.0, 1e6 }, new[] { 10.0, 1e6 + 10 }, lv), 1e-9);
        }

        // The HLSL twins' constants are the CPU's (I1Shared.cginc): the blend depth guard; the fold threshold and the tiny length
        // (OverlapRule.cginc), which the dome field's march library reads from the same place.
        [TestMethod]
        public void TheHlslTwinsCarryTheCpuConstants()
        {
            string text = File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", "I1Shared.cginc"));
            Match m = Regex.Match(text, @"#define\s+TT_MIN_BLEND_DEPTH_M\s+(\S+)");
            Assert.IsTrue(m.Success);
            Assert.AreEqual(TerrainTransform.MinBlendDepthM, float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            m = Regex.Match(text, @"#define\s+I1_MAX_LAYERS\s+(\d+)");
            Assert.AreEqual(OverlapRule.MaxLayers, int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            foreach (string fn in new[] { "float TtForward(", "float TtInverse(", "bool TtRock(", "float2 TtSlabBound(", "float2 WindAt(", "float I1TotalCover(" })
                Assert.IsTrue(text.Contains(fn), fn);
            string rule = File.ReadAllText(Path.Combine(P17I1LayoutTests.RepoRoot(), "unity", "Assets", "ReDefinitionAtmospheres", "Shaders", "OverlapRule.cginc"));
            m = Regex.Match(rule, @"#define\s+OVERLAP_FOLD_ALPHA\s+(\S+)");
            Assert.AreEqual(OverlapRule.FoldAlpha, float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            m = Regex.Match(rule, @"#define\s+OVERLAP_TINY_LENGTH\s+(\S+)");
            Assert.AreEqual(OverlapRule.TinyLengthM, float.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
            Assert.AreEqual(0.05f, OverlapRule.FoldAlpha);
            Assert.AreEqual(OverlapRule.FoldAlpha, CoverageMarch.FoldAlpha);
            Assert.AreEqual(OverlapRule.TinyLengthM, CoverageMarch.TinyLengthM);
        }
    }
}
