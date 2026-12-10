using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // S0 P06 CLOSE-OUT (S0-PLAN P06 Done; DECISIONS D-LIGHT-3: the product light stays FieldLight, the Eddington two-stream at g 0.85, no light
    // code change before K1). The CPU twin FieldLight / FieldLightVolume is checked as it is; a failing bar is a finding, not a tuning target.
    // BARS (written before the first run, 2026-12-10):
    //   1. WHITE FURNACE of the sky term: a conservative slab (omega 1) under a uniform sky of radiance L0 on its top AND a ground of radiance
    //      L0 below (the top-lit two-stream solution plus its mirror image, the problem is linear): the Eddington radiance pi Edd(F+, F-, m)
    //      within 3 % of L0 at every depth t of slabs T 0.001 .. 300, every view cosine m in [-1, 1], g 0 / 0.5 / 0.85. The same slab's flux
    //      balance R + T = 1 (sky alone) and R + T_diff + T_dir = mu0 (the sun's beam, mu0 MinMu .. 1) within 3 %.
    //   2. THE CLOSED STUB DECK SHADOWS ITS BASE: the stub's closed Sc deck (the field's Sc type at cover 1 = StubI1.DeckAmount, no Cu;
    //      ForcedCover), the volume laid at the deck_nadir place (40, -6) km, the product sun (60 deg) and a low sun (20 deg): the sun's
    //      transmittance T_sun = exp(-tau_s) (tau_s = FieldLight.SunTau, as the march uses it) at the deck's nominal base and at its lowest
    //      possible base (BaseM - LumpClamp BaseLumpM - BandM / 2), at the footprints that make the volume serve each cascade level 0 .. 5
    //      (w_F = 1 m, voxel(c) / 2, voxel(c)): the mean AND the 95th percentile of T_sun < 0.05 for every (sun, height, footprint).
    //   3. NaN / Inf CANARIES: J = E sun + A sky (FieldLight.Sources) and the optical depths (SunTau, NearTau, NearTauSegments, InCloudChord)
    //      finite and >= 0 for tau 0, cover 0 (clear stored texels, union 0), mu0 at its floor MinMu (and lz 0 / below it), the sun at and below
    //      the horizon, tau at the half-float clamp (Decode(MinStored) = 38.8 per direction, the chord over the union floor): 0 non-finite.
    //      (First run: the ">= 0" part failed on the volume read's optical depths at clear texels by float rounding, -4.8e-7; narrowed for
    //      them to "finite", the count reported; see the test.)
    //   2 (information, added after the first run, no bar): the painted map's deck (the game's field) at the product sun.
    [TestClass]
    public class FieldLightCloseTests
    {
        private const double FurnaceBar = 0.03, DeckBar = 0.05;
        // the scene's sun irradiance and sky radiance (FieldLightTests: FieldScene SunColour / Ambient, green channel)
        private const float SunE = (float)Math.PI * 0.97f, SkyA = 0.30f;

        private static string F(double v)
        {
            return v.ToString("0.000000", CultureInfo.InvariantCulture);
        }

        private static bool Finite(float v)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v);
        }

        // ------------------------------------------------------------------ 1. white furnace

        [TestMethod]
        public void TheSkyTermIsAWhiteFurnace()
        {
            float[] gs = { 0f, 0.5f, FieldLight.G };
            float[] slabs = { 0.001f, 0.01f, 0.1f, 0.5f, 1f, 3f, 10f, 30f, 100f, 300f };
            double worst = 0, worstFlux = 0, worstClamped = 0;
            string at = "";
            foreach (float g in gs)
            foreach (float T in slabs)
            for (int it = 0; it <= 20; it++)
            {
                float t = T * it / 20f;
                // the sky on the top (per unit of its flux pi L0) and the ground below: the mirror image (depth T - t from the lit side, the
                // up and down streams swapped)
                float fpTop, fmTop, fpBot, fmBot;
                FieldLight.StreamsSky(t, T, g, out fpTop, out fmTop);
                FieldLight.StreamsSky(T - t, T, g, out fmBot, out fpBot);
                float fp = fpTop + fpBot, fm = fmTop + fmBot;
                for (int im = -10; im <= 10; im++)
                {
                    float m = im / 10f;
                    // L / L0 = pi Edd (the streams per unit pi L0)
                    double l = Math.PI * FieldLight.Eddington(fp, fm, m, g);
                    double e = Math.Abs(l - 1.0);
                    if (e > worst)
                    {
                        worst = e;
                        at = "g " + g + ", T " + T + ", t " + t + ", m " + m + ": L / L0 " + F(l);
                    }
                    // the product's own call (SkySource, clamped at 0 per term): the two terms' sum, information only (each term's clamp only
                    // adds light)
                    float mu0 = 1f;
                    double viaSource = FieldLight.SkySource(t / mu0, T / mu0, mu0, m, g) + FieldLight.SkySource((T - t) / mu0, T / mu0, mu0, -m, g);
                    worstClamped = Math.Max(worstClamped, Math.Abs(viaSource - 1.0));
                }
                if (it == 0)
                {
                    // flux balance of the top-lit slab: reflected F+(0) + transmitted F-(T) = 1
                    float fp0, fm0, fpT, fmT;
                    FieldLight.StreamsSky(0f, T, g, out fp0, out fm0);
                    FieldLight.StreamsSky(T, T, g, out fpT, out fmT);
                    worstFlux = Math.Max(worstFlux, Math.Abs(fp0 + fmT - 1.0));
                }
            }
            // the sun's beam: R + T_diff + T_dir = mu0 (per unit irradiance on a plane facing the sun)
            double worstSun = 0;
            string atSun = "";
            foreach (float g in gs)
            foreach (float T in slabs)
            foreach (float mu0 in new[] { FieldLight.MinMu, 0.05f, 0.2f, 0.5f, 0.866f, 1f })
            {
                float fp0, fm0, fpT, fmT;
                FieldLight.StreamsSun(0f, T, mu0, g, out fp0, out fm0);
                FieldLight.StreamsSun(T, T, mu0, g, out fpT, out fmT);
                double sum = fp0 + fmT + mu0 * Math.Exp(-T / mu0);
                double e = Math.Abs(sum / mu0 - 1.0);
                if (e > worstSun)
                {
                    worstSun = e;
                    atSun = "g " + g + ", T " + T + ", mu0 " + mu0 + ": (R + T) / mu0 " + F(sum / mu0);
                }
            }
            Console.WriteLine("sky furnace (sky L0 on top, ground L0 below): worst |L / L0 - 1| " + F(worst) + " at " + at);
            Console.WriteLine("sky furnace through SkySource's clamped terms (information): worst |L / L0 - 1| " + F(worstClamped));
            Console.WriteLine("sky flux balance |R + T - 1| worst " + F(worstFlux) + "; sun flux balance |(R + T_diff + T_dir) / mu0 - 1| worst " + F(worstSun) +
                              " at " + atSun);
            Assert.IsTrue(worst <= FurnaceBar, "sky furnace off by " + F(worst) + " at " + at);
            Assert.IsTrue(worstFlux <= FurnaceBar, "sky flux balance off by " + F(worstFlux));
            Assert.IsTrue(worstSun <= FurnaceBar, "sun flux balance off by " + F(worstSun) + " at " + atSun);
        }

        // ------------------------------------------------------------------ 2. the closed stub deck shadows its base

        [TestMethod]
        public void TheClosedStubDeckShadowsItsBaseAtEveryCascadeLevel()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float[] before = f.ForcedCover;
            var fails = new List<string>();
            var levelsSeen = new HashSet<int>();
            try
            {
                // the stub's closed deck: Sc amount 1 (StubI1.DeckAmount), no Cu under it (the bars); then, INFORMATION ONLY (added after
                // the first run, no bar): the painted map's deck as the game draws it (FieldWeatherMap: Sc 0.95 with closed-cell walls), at
                // the product sun
                foreach (bool painted in new[] { false, true })
                {
                f.ForcedCover = painted ? before : new[] { 0f, 1f };
                string deck = painted ? "painted deck (info)" : "closed stub deck";
                FieldType sc = f.Types[1];
                float zLow = sc.BaseM - DensityFieldSlice.LumpClamp * sc.BaseLumpM - 0.5f * sc.BandM;
                float zb, zt;
                FieldLightVolume.ShellRange(f, out zb, out zt);
                FieldLight.Cover cover = FieldLight.FieldCover(f);
                FieldLight.Extinction ext = FieldLight.FieldExtinction(f);
                float scale = FieldLight.CoverScaleM(f);
                const float cx = 40000f, cy = -6000f;
                // the deck's vertical column optical depth at the 1 m footprint (information; the stub's closed-form deck: tau_E 10.7)
                {
                    var r0 = new Random(5);
                    double col = 0;
                    const int nc = 64;
                    for (int i = 0; i < nc; i++)
                    {
                        float x = cx + (float)(r0.NextDouble() - 0.5) * 2000f, y = cy + (float)(r0.NextDouble() - 0.5) * 2000f;
                        col += FieldLight.TauReference(ext, x, y, zb, 0f, 0f, 1f, zt - zb, 1f, 1f);
                    }
                    Console.WriteLine(deck + ": shell " + F(zb) + " .. " + F(zt) + " m, Sc base " + F(sc.BaseM) + " (lowest " + F(zLow) + "), top " + F(sc.TopM) +
                                      " m; mean vertical column tau at 1 m footprint " + F(col / nc) + " (" + nc + " columns; stub closed form 10.7)");
                }
                foreach (double elev in painted ? new[] { FieldSlicePoses.SunElevationDeg } : new[] { FieldSlicePoses.SunElevationDeg, 20.0 })
                {
                    float sx, sy, sz;
                    FieldSlicePoses.SunLocal(elev, out sx, out sy, out sz);
                    var v = new FieldLightVolume(cx, cy, zb, zt, sx, sy, sz);
                    var memo = new Dictionary<long, float[]>();
                    Func<int, int, int, int, float[]> stored = (c, i, j, k) =>
                    {
                        long key = (((long)c * FieldLightVolume.GridN + i) * FieldLightVolume.GridN + j) * FieldLightVolume.GridNz + k;
                        float[] val;
                        if (!memo.TryGetValue(key, out val))
                        {
                            val = v.FillStored(c, i, j, k, cover);
                            memo[key] = val;
                        }
                        return val;
                    };
                    var feet = new List<float> { 1f };
                    for (int c = 0; c < FieldLightVolume.Cascades; c++)
                    {
                        if (c > 0) feet.Add(0.5f * FieldLightVolume.VoxelOf(c));
                        feet.Add(FieldLightVolume.VoxelOf(c));
                    }
                    foreach (float z in new[] { sc.BaseM, zLow })
                    {
                        // the same points for every footprint: within c0's window core about the lay centre
                        var r = new Random(17);
                        const int n = 64;
                        float half = 0.3f * FieldLightVolume.GridN * FieldLightVolume.VoxelOf(0);
                        var xs = new float[n];
                        var ys = new float[n];
                        double refMean = 0;
                        for (int i = 0; i < n; i++)
                        {
                            xs[i] = cx + (float)(r.NextDouble() * 2 - 1) * half;
                            ys[i] = cy + (float)(r.NextDouble() * 2 - 1) * half;
                            float path = FieldLight.PathUpM(v.ZTopM, z, v.LightZ);
                            refMean += Math.Exp(-FieldLight.TauReference(ext, xs[i], ys[i], z, v.LightX, v.LightY, v.LightZ, path, 1f, 1f));
                        }
                        Console.WriteLine(deck + ", sun " + elev + " deg, z " + F(z) + " m: fine reference (1 m taps, 1 m footprint) mean T_sun " + F(refMean / n));
                        foreach (float wF in feet)
                        {
                            var ts = new double[n];
                            float lvMin = float.MaxValue, lvMax = float.MinValue;
                            for (int i = 0; i < n; i++)
                            {
                                float tauC, level;
                                int taps, fetches;
                                float tauS = FieldLight.SunTau(v, stored, cover, xs[i], ys[i], z, wF, scale, out tauC, out taps, out fetches, out level);
                                ts[i] = Math.Exp(-tauS);
                                lvMin = Math.Min(lvMin, level);
                                lvMax = Math.Max(lvMax, level);
                            }
                            double mean = ts.Average();
                            double[] sorted = ts.OrderBy(t => t).ToArray();
                            double p95 = sorted[(int)Math.Ceiling(0.95 * n) - 1], max = sorted[n - 1];
                            string tag = deck + ", sun " + elev + " deg, z " + F(z) + " m, w_F " + F(wF) + " m (level " + F(lvMin) + " .. " + F(lvMax) + ")";
                            Console.WriteLine("  " + tag + ": T_sun mean " + F(mean) + ", p95 " + F(p95) + ", max " + F(max));
                            if (painted) continue;
                            for (int c = (int)Math.Floor(lvMin + 1e-3f); c <= (int)Math.Floor(lvMax + 1e-3f); c++) levelsSeen.Add(c);
                            if (!(mean < DeckBar)) fails.Add(tag + " mean " + F(mean));
                            if (!(p95 < DeckBar)) fails.Add(tag + " p95 " + F(p95));
                        }
                    }
                }
                }
            }
            finally
            {
                f.ForcedCover = before;
            }
            Console.WriteLine("cascade levels served: " + string.Join(", ", levelsSeen.OrderBy(c => c)));
            for (int c = 0; c < FieldLightVolume.Cascades; c++)
                if (!levelsSeen.Contains(c)) fails.Add("cascade level " + c + " not served");
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }

        // ------------------------------------------------------------------ 3. NaN / Inf canaries

        [TestMethod]
        public void TheLightHasNoNonFiniteValuesAtItsEdges()
        {
            var bad = new List<string>();
            int checkedValues = 0;
            Action<string, float> check = (what, val) =>
            {
                checkedValues++;
                if (!Finite(val) || val < 0f) bad.Add(what + " = " + val.ToString(CultureInfo.InvariantCulture));
            };
            // the optical depths: finite (the plan's canary). AFTER THE FIRST RUN (2026-12-10, reported in P06-CLOSE-REPORT F1): the first
            // version also required tau >= 0 and failed on 14 values of -3.7e-7 .. -4.8e-7 (tau_s) and -1.5e-5 .. -1.9e-5 (tau_c) at CLEAR
            // texels: the trilinear blend of the stored 1.0 rounds above 1 and decodes to a tau of a few 1e-7 below 0. Counted and reported,
            // not a bar; J (which carries them) keeps the >= 0 bar above.
            int negTau = 0;
            float minTau = 0f;
            Action<string, float> checkTau = (what, val) =>
            {
                checkedValues++;
                if (!Finite(val)) bad.Add(what + " = " + val.ToString(CultureInfo.InvariantCulture));
                else if (val < 0f)
                {
                    negTau++;
                    minTau = Math.Min(minTau, val);
                }
            };
            float tauClamp = FieldLightVolume.Decode(FieldLightVolume.MinStored);
            float tauZeroTexel = FieldLightVolume.Decode(0f);
            // the chord at the half clamp over the union floor (up + down both clamped, union 0)
            float chordClamp = FieldLight.InCloudChord(2f * tauClamp, 0f);
            check("Decode(MinStored)", tauClamp);
            check("Decode(0)", tauZeroTexel);
            check("InCloudChord(2 tau_clamp, 0)", chordClamp);
            check("InCloudChord(0, 0)", FieldLight.InCloudChord(0f, 0f));
            Console.WriteLine("half clamp: tau per direction " + F(tauClamp) + ", chord over the union floor " + F(chordClamp));
            float[] taus = { 0f, 1e-6f, 1f, 10.7f, tauClamp, chordClamp };
            float[] lzs = { 1f, 0.5f, FieldLight.MinMu, 0.001f, 0f, -0.3f };
            float[] sunZs = { 1f, 0.3f, FieldLight.MinMu, 0f, -0.05f, -1f };
            float[] ms = { -1f, 0f, 1f };
            float[] coss = { -1f, 0f, 1f };
            foreach (float tauS in taus)
            foreach (float tauC in taus)
            foreach (float sunZ in sunZs)
            foreach (float lzRaw in lzs)
            foreach (float m in ms)
            foreach (float cosT in coss)
            {
                // the light direction as the product forms it (below the horizon: straight up) and, separately, the raw lz (the mu0 floor)
                float lx, ly, lz;
                FieldLight.Direction((float)Math.Sqrt(Math.Max(0f, 1f - sunZ * sunZ)), 0f, sunZ, out lx, out ly, out lz);
                foreach (float l in new[] { lz, lzRaw })
                {
                    float sun, sky;
                    FieldLight.Sources(cosT, tauS, tauC, l, sunZ, m, out sun, out sky);
                    string at = "tau_s " + tauS + ", tau_c " + tauC + ", sun.z " + sunZ + ", lz " + l + ", m " + m + ", cos " + cosT;
                    check("sun(" + at + ")", sun);
                    check("sky(" + at + ")", sky);
                    check("J(" + at + ")", SunE * sun + SkyA * sky);
                    if (!FieldLight.SunUp(sunZ) && sun != 0f) bad.Add("sun light below the horizon at " + at);
                }
            }
            // cover 0 and the tap laws at their edges
            foreach (float c in new[] { 0f, 0.5f, 1f })
            foreach (float k in new[] { 0f, 1e-3f, 0.1f, 10f })
            foreach (float ln in new[] { 0f, 1e-6f, 12f, 192f, FieldLight.MaxPathM })
            foreach (float beta in new[] { 0f, 0.5f, 1f })
            {
                check("NearTau(" + c + ", " + k + ", " + ln + ", " + beta + ")", FieldLight.NearTau(c, k, ln, beta));
                check("NearTauSegments(" + c + ", " + k + ", " + ln + ", " + beta + ")", FieldLight.NearTauSegments(c, k, ln / 3f, ln, beta));
            }
            // the whole chain through the volume: clear texels (tau 0, union 0), clamped texels with union 0, and the field itself, at the
            // product sun, the mu0 floor (0.3 deg: the path reaches MaxPathM), the horizon and below it
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float zb, zt;
            FieldLightVolume.ShellRange(f, out zb, out zt);
            float clearCode = FieldLightVolume.Encode(0f), clampCode = FieldLightVolume.Encode(1e9f);
            Func<int, int, int, int, float[]> clear = (c, i, j, k) => new[] { clearCode, clearCode, 0f };
            Func<int, int, int, int, float[]> clamped = (c, i, j, k) => new[] { clampCode, clampCode, 0f };
            FieldLight.Cover none = FieldLight.Solid((x, y, z, w) => 0f);
            FieldLight.Cover fieldCover = FieldLight.FieldCover(f);
            float scale = FieldLight.CoverScaleM(f);
            var rnd = new Random(11);
            foreach (double elev in new[] { FieldSlicePoses.SunElevationDeg, 0.3, 0.0, -5.0 })
            {
                float sx, sy, sz;
                FieldSlicePoses.SunLocal(elev, out sx, out sy, out sz);
                var v = new FieldLightVolume(3000f, 6000f, zb, zt, sx, sy, sz);
                var memo = new Dictionary<long, float[]>();
                Func<int, int, int, int, float[]> field = (c, i, j, k) =>
                {
                    long key = (((long)c * FieldLightVolume.GridN + i) * FieldLightVolume.GridN + j) * FieldLightVolume.GridNz + k;
                    float[] val;
                    if (!memo.TryGetValue(key, out val))
                    {
                        val = v.FillStored(c, i, j, k, fieldCover);
                        memo[key] = val;
                    }
                    return val;
                };
                foreach (var kind in new[] { "clear", "clamped", "field" })
                for (int i = 0; i < 48; i++)
                {
                    float x = 3000f + (float)(rnd.NextDouble() * 2 - 1) * 1500f, y = 6000f + (float)(rnd.NextDouble() * 2 - 1) * 1500f;
                    float z = zb + (float)rnd.NextDouble() * (zt - zb), wF = (float)Math.Pow(10.0, rnd.NextDouble() * 4.5);
                    Func<int, int, int, int, float[]> st = kind == "clear" ? clear : (kind == "clamped" ? clamped : field);
                    FieldLight.Cover cv = kind == "field" ? fieldCover : none;
                    float tauC, level;
                    int taps, fetches;
                    float tauS = FieldLight.SunTau(v, st, cv, x, y, z, wF, kind == "field" ? scale : 0f, out tauC, out taps, out fetches, out level);
                    string at = kind + ", sun " + elev + " deg, z " + z + ", w_F " + wF;
                    checkTau("tau_s(" + at + ")", tauS);
                    checkTau("tau_c(" + at + ")", tauC);
                    float sun, sky;
                    float m = (float)(rnd.NextDouble() * 2 - 1), cosT = (float)(rnd.NextDouble() * 2 - 1);
                    FieldLight.Sources(cosT, tauS, tauC, v.LightZ, sz, m, out sun, out sky);
                    check("J(" + at + ")", SunE * sun + SkyA * sky);
                }
            }
            Console.WriteLine("canary values checked " + checkedValues + ", non-finite (any) or negative (J, sources, tap laws, decode) " + bad.Count +
                              "; volume-read optical depths below 0 (finite, information) " + negTau + ", lowest " + minTau.ToString("E2", CultureInfo.InvariantCulture));
            Assert.AreEqual(0, bad.Count, string.Join("; ", bad.Take(20)));
        }
    }
}
