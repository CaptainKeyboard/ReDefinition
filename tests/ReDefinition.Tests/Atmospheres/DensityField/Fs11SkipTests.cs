using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // FS11 (D) THE IN-LAYER SKIP FROM LOCAL RANGES (DensityFieldSlice.InLayerBallClear, the CPU measurement switch InLayerSkipOn; S0-PLAN FS11
    // (D); bars written before the first run, 2026-12-07, as FS10's for the local ceiling):
    //   soundness: Fs7ClearAirTests.TheClearDistanceHoldsNoCloudAtTheMarchAndFineFootprints with the switch on (0 violations);
    //   the march against a fine-step reference (0.5 m / 1 m floors, N_max 4096, the slab-only clear distance) at every 64th pixel of
    //   ground_up, near_side, low_above, flight_3km: mean and p99 of |alpha_on - alpha_ref| <= off + 1/255;
    //   reported: samples per marched ray on / off / reference. The decision (built on the GPU only at >= 20 % fewer samples at ground_up and
    //   near_side) is the report's, not a bar.
    [TestClass]
    public class Fs11SkipTests
    {
        private const double Tolerance = 1.0 / 255.0;

        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        private static double P99(List<double> v)
        {
            var s = new List<double>(v);
            s.Sort();
            return s.Count > 0 ? s[(int)(0.99 * (s.Count - 1))] : 0;
        }

        // The bound's terms (no bar) at clear in-layer points of the Cu field (cover from the map), footprint 1 m, ball 8 / 32 m: medians of
        // g_lo, gf_hi, G_hi FootScale Dn, Dn, rLo, rHi, s_lo, M_U,hi, bn; the shares of (i) 2 rLo >= Dn and (ii) g_lo - gf_hi >= Dn FootScale
        // G_hi; and the point's own g - gf and G (the slack the bound loses).
        [TestMethod, TestCategory("Explore")]
        public void ExploreInLayerBoundTerms()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldType t = f.Types[0];
            var terms = new float[10];
            f.InLayerTerms = terms;
            var r = new Random(5);
            var fp = new float[4];
            try
            {
                foreach (float rb in new[] { 8f, 32f })
                {
                    var cols = new List<float>[12];
                    for (int c = 0; c < cols.Length; c++) cols[c] = new List<float>();
                    int n = 0, ok1 = 0, ok2 = 0;
                    for (int i = 0; i < 20000 && n < 1500; i++)
                    {
                        float x = -20000f + (float)r.NextDouble() * 20000f, y = -20000f + (float)r.NextDouble() * 20000f;
                        float z = t.BaseM + (float)r.NextDouble() * (t.TopM - t.BaseM);
                        float clr;
                        if (f.Sample(x, y, z, 1f, 6f, 0f, 0.5f, 0.866f, 0f, out clr).CVol > 0f) continue;
                        float cuMin, cuMax, scMin, scMax, edge;
                        f.Map.CellBound(x, y, out cuMin, out cuMax, out scMin, out scMax, out edge);
                        if (!(cuMax > 0f) || scMax > 0f || edge < rb) continue;
                        n++;
                        DensityFieldSlice.CeilingCell cell = f.CeilingCellBaked(0, DensityFieldSlice.CoverByte(cuMin), DensityFieldSlice.CoverByte(cuMax));
                        f.InLayerBallClear(t, cuMin, cuMax, cell, x, y, rb, 1f + 0.001f * rb, 8f * 0.866f, 0.5f);
                        for (int c = 0; c < 10; c++) cols[c].Add(terms[c]);
                        if (2f * terms[4] >= terms[3]) ok1++;
                        if (terms[0] - terms[1] >= terms[3] * t.FootScale * terms[2]) ok2++;
                        float[] m4 = new float[4];
                        f.Map.Sample(x, y, m4);
                        f.FootAt(t, x, y, 1f, fp);
                        cols[10].Add(DensityFieldSlice.LocalThreshold(t.ThresholdCoverOf(m4[0], 1f), fp[2]) - fp[0]);
                        cols[11].Add(fp[1]);
                    }
                    string[] names = { "g_lo", "gf_hi", "G_hi", "Dn", "rLo", "rHi", "s_lo", "M_U_hi", "bn", "vertices", "own e = gf - g", "own G" };
                    var line = new System.Text.StringBuilder("ball " + rb + " m, " + n + " clear in-layer points: ");
                    for (int c = 0; c < cols.Length; c++)
                    {
                        cols[c].Sort();
                        line.Append(names[c] + " " + F(cols[c].Count > 0 ? cols[c][cols[c].Count / 2] : 0) + "; ");
                    }
                    line.Append("share (i) " + F(ok1 / (double)Math.Max(n, 1)) + ", (ii) " + F(ok2 / (double)Math.Max(n, 1)) + "; FootScale " + F(t.FootScale));
                    Console.WriteLine(line.ToString());
                }
            }
            finally
            {
                f.InLayerTerms = null;
            }
        }

        [TestMethod]
        public void TheInLayerSkipHoldsNoCloudAtTheMarchAndFineFootprints()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            bool on0 = f.InLayerSkipOn;
            f.InLayerSkipOn = true;
            try
            {
                new Fs7ClearAirTests().TheClearDistanceHoldsNoCloudAtTheMarchAndFineFootprints();
            }
            finally
            {
                f.InLayerSkipOn = on0;
            }
        }

        [TestMethod]
        public void TheInLayerSkipKeepsTheMarchAgainstAFineStepReference()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float slope0 = f.ClearFootSlope;
            bool on0 = f.InLayerSkipOn;
            var product = new MarchSettings { MinStepM = 1.5f, ClearFloorM = 6f, CapSamples = 8f, NMax = 256f, Requeries = 1f };
            var fine = new MarchSettings { MinStepM = 0.5f, ClearFloorM = 1f, CapSamples = 8f, NMax = 4096f, Requeries = 1f };
            PlaceFrame place = S0MarchPoses.Place;
            OccupiedRegion region = Fs11Explore.Region(f);
            var fails = new List<string>();
            try
            {
                foreach (string view in new[] { "ground_up", "near_side", "low_above", "flight_3km" })
                {
                    MarchCamera cam = Fs11Explore.Camera(view, region.TopM);
                    MarchConstants kp = MarchConstants.Build(cam, Fs11Explore.DisplayH, place, region, product, f.OverlapLengthM, 0);
                    MarchConstants kf = MarchConstants.Build(cam, Fs11Explore.DisplayH, place, region, fine, f.OverlapLengthM, 0);
                    var aOn = new List<float>();
                    var aOff = new List<float>();
                    var aRef = new List<float>();
                    var cOn = new FieldRayMarch.Counts();
                    var cOff = new FieldRayMarch.Counts();
                    var cRef = new FieldRayMarch.Counts();
                    for (int py = 32; py < cam.Height; py += 64)
                        for (int px = 32; px < cam.Width; px += 64)
                        {
                            float xi = (float)((0.5 + 0.6180339887 * px + 0.7548776662 * py) % 1.0);
                            f.ClearFootSlope = FieldRayMarch.Footprint(kp, 1f);
                            f.InLayerSkipOn = true;
                            aOn.Add(FieldRayMarch.Pixel(f, cam, place, kp, px, py, xi, new FieldRayMarch.Rule(), cOn));
                            f.InLayerSkipOn = false;
                            aOff.Add(FieldRayMarch.Pixel(f, cam, place, kp, px, py, xi, new FieldRayMarch.Rule(), cOff));
                            f.ClearFootSlope = FieldRayMarch.Footprint(kf, 1f);
                            aRef.Add(FieldRayMarch.Pixel(f, cam, place, kf, px, py, xi, new FieldRayMarch.Rule { Ceiling = false }, cRef));
                        }
                    var dOn = new List<double>();
                    var dOff = new List<double>();
                    for (int i = 0; i < aOn.Count; i++)
                    {
                        dOn.Add(Math.Abs(aOn[i] - aRef[i]));
                        dOff.Add(Math.Abs(aOff[i] - aRef[i]));
                    }
                    double mOn = 0, mOff = 0;
                    foreach (double d in dOn) mOn += d;
                    foreach (double d in dOff) mOff += d;
                    mOn /= Math.Max(dOn.Count, 1);
                    mOff /= Math.Max(dOff.Count, 1);
                    double pOn = P99(dOn), pOff = P99(dOff);
                    double sOn = cOn.Samples / (double)Math.Max(cOn.MarchedRays, 1), sOff = cOff.Samples / (double)Math.Max(cOff.MarchedRays, 1);
                    Console.WriteLine(view + ": " + aOn.Count + " rays; samples / marched ray: in-layer skip on " + F(sOn) + ", off " + F(sOff) + " (" +
                                      (100.0 * (1.0 - sOn / Math.Max(sOff, 1e-9))).ToString("0.0", CultureInfo.InvariantCulture) + " % fewer), fine reference " +
                                      F(cRef.Samples / (double)Math.Max(cRef.MarchedRays, 1)) + "; skips " + F(cOn.SkipSteps / (double)Math.Max(cOn.Steps, 1)) + " vs " +
                                      F(cOff.SkipSteps / (double)Math.Max(cOff.Steps, 1)) + " of the steps; |alpha - reference| mean on " + F(mOn) + ", off " + F(mOff) +
                                      ", p99 on " + F(pOn) + ", off " + F(pOff));
                    if (!(mOn <= mOff + Tolerance)) fails.Add(view + " mean " + F(mOn) + " > " + F(mOff) + " + 1/255");
                    if (!(pOn <= pOff + Tolerance)) fails.Add(view + " p99 " + F(pOn) + " > " + F(pOff) + " + 1/255");
                }
            }
            finally
            {
                f.ClearFootSlope = slope0;
                f.InLayerSkipOn = on0;
            }
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }
    }
}
