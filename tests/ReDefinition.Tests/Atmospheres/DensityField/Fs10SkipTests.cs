using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // FS10 (4) THE LOCAL DOME CEILING against a FINE-STEP REFERENCE (S0-PLAN FS10 (4), D3-P04f kept part; bars written before the first
    // run, 2026-12-07). The CPU march (FieldRayMarch, the scene's product settings) with the local ceiling on and off, and a fine-step
    // reference (every step rule 1/8 of the product's, N_max 4096 never hit, the slab-only clear distance, the mean over 4 sample offsets;
    // FineReference, gf-pkg-7) at every 64th pixel of ground_up, near_side, low_above and flight_3km:
    //   the skip may not cost more than the decided tolerance against the reference: mean |alpha_on - alpha_ref| <= mean |alpha_off -
    //   alpha_ref| + 1 / 255, and the same for the 99th percentile;
    //   reported: samples per marched ray on / off / reference.
    // The soundness of the clear distance itself (no cloud inside it at the march and fine footprints) is
    // Fs7ClearAirTests.TheClearDistanceHoldsNoCloudAtTheMarchAndFineFootprints (it runs through the same SampleDome).
    [TestClass]
    public class Fs10SkipTests
    {
        private const double Tolerance = 1.0 / 255.0;

        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        // gf-pkg-7 (coordinator decision 2026-12-19: the REFERENCE was defective, the bar stays): the fine reference is fine in every view.
        // Before, it took the product's c_step 4, alpha_max 0.25 and h_cell, so at flight_3km (steps of ~21 m set by c_step w) it marched the
        // product's own lattice (34.2 samples per ray against the product's 34.1; ExploreLocalCeilingFlight3kmByTables / Ray). Now every step
        // rule is 1/8 of the product's (c_step, alpha_max, the floors, h_cell via 8x the vertical cells), the N_max cap is 4096 and must never be
        // hit (asserted), and the reference alpha is the mean over RefOffsets sample offsets xi + j / RefOffsets (the per-pixel offset's own
        // phase averaged out).
        internal const int RefFactor = 8, RefOffsets = 4;

        internal static MarchSettings FineReference(MarchSettings p)
        {
            return new MarchSettings
            {
                AlphaMax = p.AlphaMax / RefFactor, CStep = p.CStep / RefFactor, MinStepM = p.MinStepM / RefFactor, ClearFloorM = p.ClearFloorM / RefFactor,
                VerticalCells = p.VerticalCells * RefFactor, CapSamples = p.CapSamples, NMax = 4096f, Requeries = p.Requeries, KLod = p.KLod, TMin = p.TMin,
            };
        }

        internal static float FineAlpha(DensityFieldSlice f, MarchCamera cam, PlaceFrame place, MarchConstants kf, int px, int py, float xi, FieldRayMarch.Counts c)
        {
            double a = 0;
            for (int j = 0; j < RefOffsets; j++)
            {
                float x = xi + j / (float)RefOffsets;
                x -= (float)Math.Floor(x);
                a += FieldRayMarch.Pixel(f, cam, place, kf, px, py, x, new FieldRayMarch.Rule { Ceiling = false }, c);
            }
            return (float)(a / RefOffsets);
        }

        private static double P99(List<double> v)
        {
            var s = new List<double>(v);
            s.Sort();
            return s.Count > 0 ? s[(int)(0.99 * (s.Count - 1))] : 0;
        }

        // The local ceiling's terms (no bar): the channel bounds, and at the Cu genus over random points of the Cu field (cover from the map,
        // footprints 2 / 8 / 32 m, the ball 32 m) the margins dm / da and the bound's height above the layer top against the sample's own dome
        // top (semiH at its m, a).
        [TestMethod, TestCategory("Explore")]
        public void ExploreLocalCeilingTerms()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            FieldType t = f.Types[0];
            var lc = new float[4];
            f.LocalCeilingConstants(t, lc);
            f.Foot.EnsureChannelBounds();
            Console.WriteLine("channel B: max |delta0| " + F(f.Foot.MaxDelta0[2]) + ", max |v| " + F(f.Foot.MaxAbs0[2]) + "; channel A: " + F(f.Foot.MaxDelta0[3]) + ", " +
                              F(f.Foot.MaxAbs0[3]) + "; texel " + F(f.Foot.TexelM) + " m, grid " + F(f.Foot.GridM) + " m, blend slope max " + F(FootprintField.BlendSlopeMax) +
                              "; SlopeM " + F(lc[0]) + ", SlopeA " + F(lc[1]) + " per m, LodUnitM " + F(lc[2]) + ", LodUnitA " + F(lc[3]) + "; warp gain " + F(f.LocalWarpGain));
            var r = new Random(3);
            var fp = new float[4];
            foreach (float w in new[] { 2f, 8f, 32f })
            {
                double sumTop = 0, sumOwn = 0;
                int n = 0, finite = 0;
                for (int i = 0; i < 2000; i++)
                {
                    float x = -20000f + (float)r.NextDouble() * 20000f, y = -20000f + (float)r.NextDouble() * 20000f;
                    float cuMin, cuMax, scMin, scMax, edge;
                    f.Map.CellBound(x, y, out cuMin, out cuMax, out scMin, out scMax, out edge);
                    if (!(cuMax > 0f)) continue;
                    f.FootAt(t, x, y, w, fp);
                    float lod = f.FootLod(t, w);
                    DensityFieldSlice.CeilingCell cell = f.CeilingCellOf(t, cuMin, cuMax);
                    float top = f.LocalCeilingM(t, cell, cuMin, cuMax, fp[2], fp[3], lod, f.LocalCeilingRadiusM, w, 0f, 0.7f);
                    float own = t.BaseM + t.BaseLumpM * Math.Max(-2.5f, Math.Min(2.5f, fp[3]))
                                + DensityFieldSlice.TopShare(t, 0.5f * (cuMin + cuMax), -fp[2]) * t.TopFill * (t.TopM - t.BaseM);
                    n++;
                    sumOwn += own - t.TopM;
                    if (!float.IsInfinity(top))
                    {
                        finite++;
                        sumTop += top - t.TopM;
                    }
                }
                Console.WriteLine("w " + w + ": " + n + " points, finite local bounds " + finite + ", mean bound - TopM " + F(finite > 0 ? sumTop / finite : double.NaN) +
                                  " m, mean own dome top - TopM " + F(sumOwn / Math.Max(n, 1)) + " m");
            }
        }

        // gf-pkg-7 DIAGNOSIS (Explore, no bar): flight_3km of the test below with the current threshold tables and with the tables of the
        // file in RD_OLD_TABLES (one line per type, 13 x 16 floats), the rays whose |alpha_on - ref| exceeds |alpha_off - ref| most.
        [TestMethod, TestCategory("Explore")]
        public void ExploreLocalCeilingFlight3kmByTables()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float[][] now = { f.Types[0].ThresholdCover, f.Types[1].ThresholdCover };
            string path = Environment.GetEnvironmentVariable("RD_OLD_TABLES");
            var sets = new List<KeyValuePair<string, float[][]>> { new KeyValuePair<string, float[][]>("new", now) };
            if (!string.IsNullOrEmpty(path) && System.IO.File.Exists(path))
            {
                string[] lines = System.IO.File.ReadAllLines(path);
                var old = new float[2][];
                for (int ti = 0; ti < 2; ti++)
                    old[ti] = Array.ConvertAll(lines[ti].Trim().Split(' '), s => float.Parse(s, CultureInfo.InvariantCulture));
                sets.Add(new KeyValuePair<string, float[][]>("old", old));
            }
            float slope0 = f.ClearFootSlope;
            bool on0 = f.LocalCeilingOn;
            var product = new MarchSettings { MinStepM = 1.5f, ClearFloorM = 6f, CapSamples = 8f, NMax = 256f, Requeries = 1f };
            var fine = new MarchSettings { MinStepM = 0.5f, ClearFloorM = 1f, CapSamples = 8f, NMax = 4096f, Requeries = 1f };
            PlaceFrame place = S0MarchPoses.Place;
            double bottom = Math.Min(f.Types[0].BaseM, f.Types[1].BaseM), top = Math.Max(f.Types[0].TopM, f.Types[1].TopM);
            var region = new OccupiedRegion(bottom, top, place.Point(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, 0.5 * (bottom + top)),
                Math.Sqrt(2.0) * 0.5 * f.Map.Nx * f.Map.TexelM, f.GroundM);
            try
            {
                foreach (KeyValuePair<string, float[][]> set in sets)
                {
                    f.Types[0].ThresholdCover = set.Value[0];
                    f.Types[1].ThresholdCover = set.Value[1];
                    MarchCamera cam = FieldSlicePoses.Pose("flight_3km", top);
                    MarchConstants kp = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, region, product, f.OverlapLengthM, 0);
                    MarchConstants kf = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, region, fine, f.OverlapLengthM, 0);
                    var rows = new List<double[]>();
                    var dOn = new List<double>();
                    var dOff = new List<double>();
                    for (int py = 32; py < cam.Height; py += 64)
                        for (int px = 32; px < cam.Width; px += 64)
                        {
                            float xi = (float)((0.5 + 0.6180339887 * px + 0.7548776662 * py) % 1.0);
                            var cOn = new FieldRayMarch.Counts();
                            var cOff = new FieldRayMarch.Counts();
                            var cRef = new FieldRayMarch.Counts();
                            f.ClearFootSlope = FieldRayMarch.Footprint(kp, 1f);
                            f.LocalCeilingOn = true;
                            float on = FieldRayMarch.Pixel(f, cam, place, kp, px, py, xi, new FieldRayMarch.Rule(), cOn);
                            f.LocalCeilingOn = false;
                            float off = FieldRayMarch.Pixel(f, cam, place, kp, px, py, xi, new FieldRayMarch.Rule(), cOff);
                            f.ClearFootSlope = FieldRayMarch.Footprint(kf, 1f);
                            float rf = FieldRayMarch.Pixel(f, cam, place, kf, px, py, xi, new FieldRayMarch.Rule { Ceiling = false }, cRef);
                            dOn.Add(Math.Abs(on - rf));
                            dOff.Add(Math.Abs(off - rf));
                            rows.Add(new double[] { px, py, on, off, rf, cOn.Samples, cOff.Samples, cOn.SkipSteps, cOff.SkipSteps });
                        }
                    Console.WriteLine(set.Key + " tables: p99 on " + F(P99(dOn)) + ", off " + F(P99(dOff)));
                    rows.Sort((a, b) => (Math.Abs(b[2] - b[4]) - Math.Abs(b[3] - b[4])).CompareTo(Math.Abs(a[2] - a[4]) - Math.Abs(a[3] - a[4])));
                    for (int i = 0; i < 6 && i < rows.Count; i++)
                    {
                        double[] q = rows[i];
                        Console.WriteLine("  px " + q[0] + " py " + q[1] + ": on " + F(q[2]) + " off " + F(q[3]) + " ref " + F(q[4]) + "; samples on " + q[5] + " off " + q[6] + ", skips on " + q[7]
                                          + " off " + q[8]);
                    }
                    var sOn = new List<double>(dOn);
                    sOn.Sort();
                    var sOff = new List<double>(dOff);
                    sOff.Sort();
                    var tail = new System.Text.StringBuilder("  largest |on - ref|:");
                    for (int i = sOn.Count - 1; i >= sOn.Count - 8; i--) tail.Append(" " + F(sOn[i]));
                    tail.Append("; largest |off - ref|:");
                    for (int i = sOff.Count - 1; i >= sOff.Count - 8; i--) tail.Append(" " + F(sOff[i]));
                    Console.WriteLine(tail.ToString() + " (" + sOn.Count + " rays)");
                }
            }
            finally
            {
                f.Types[0].ThresholdCover = now[0];
                f.Types[1].ThresholdCover = now[1];
                f.ClearFootSlope = slope0;
                f.LocalCeilingOn = on0;
            }
        }

        // gf-pkg-7 DIAGNOSIS (Explore, no bar): the one flight_3km ray (px 96, py 224) whose alpha differs with the local ceiling on / off: the
        // kept samples of both marches and the skip check (every clear skip's span at 0.5 m).
        [TestMethod, TestCategory("Explore")]
        public void ExploreLocalCeilingFlight3kmRay()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float slope0 = f.ClearFootSlope;
            bool on0 = f.LocalCeilingOn;
            var product = new MarchSettings { MinStepM = 1.5f, ClearFloorM = 6f, CapSamples = 8f, NMax = 256f, Requeries = 1f };
            PlaceFrame place = S0MarchPoses.Place;
            double bottom = Math.Min(f.Types[0].BaseM, f.Types[1].BaseM), top = Math.Max(f.Types[0].TopM, f.Types[1].TopM);
            var region = new OccupiedRegion(bottom, top, place.Point(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, 0.5 * (bottom + top)),
                Math.Sqrt(2.0) * 0.5 * f.Map.Nx * f.Map.TexelM, f.GroundM);
            MarchCamera cam = FieldSlicePoses.Pose("flight_3km", top);
            MarchConstants kp = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, region, product, f.OverlapLengthM, 0);
            const int px = 96, py = 224;
            float xi = (float)((0.5 + 0.6180339887 * px + 0.7548776662 * py) % 1.0);
            try
            {
                foreach (bool on in new[] { true, false })
                {
                    f.ClearFootSlope = FieldRayMarch.Footprint(kp, 1f);
                    f.LocalCeilingOn = on;
                    var c = new FieldRayMarch.Counts();
                    var rule = new FieldRayMarch.Rule { Log = new List<float[]>(), CheckSkipStepM = 0.5f };
                    float a = FieldRayMarch.Pixel(f, cam, place, kp, px, py, xi, rule, c);
                    Console.WriteLine((on ? "ON" : "OFF") + ": alpha " + F(a) + ", skips " + c.SkipSteps + ", skip checks " + c.SkipChecks + ", violations " + c.SkipViolations);
                    foreach (float[] s in rule.Log)
                        if (s[2] > 0f || on) Console.WriteLine("  ts " + F(s[0]) + " dl " + F(s[1]) + " c " + F(s[2]));
                }
            }
            finally
            {
                f.ClearFootSlope = slope0;
                f.LocalCeilingOn = on0;
            }
        }

        [TestMethod]
        public void TheLocalCeilingKeepsTheMarchAgainstAFineStepReference()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            float slope0 = f.ClearFootSlope;
            bool on0 = f.LocalCeilingOn;
            var product = new MarchSettings { MinStepM = 1.5f, ClearFloorM = 6f, CapSamples = 8f, NMax = 256f, Requeries = 1f };
            MarchSettings fine = FineReference(product);
            PlaceFrame place = S0MarchPoses.Place;
            double bottom = Math.Min(f.Types[0].BaseM, f.Types[1].BaseM), top = Math.Max(f.Types[0].TopM, f.Types[1].TopM);
            var region = new OccupiedRegion(bottom, top, place.Point(StubPlace.LatitudeDeg, StubPlace.LongitudeDeg, 0.5 * (bottom + top)),
                Math.Sqrt(2.0) * 0.5 * f.Map.Nx * f.Map.TexelM, f.GroundM);
            var fails = new List<string>();
            try
            {
                foreach (string view in new[] { "ground_up", "near_side", "low_above", "flight_3km" })
                {
                    MarchCamera cam = FieldSlicePoses.Pose(view, top);
                    MarchConstants kp = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, region, product, f.OverlapLengthM, 0);
                    MarchConstants kf = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, place, region, fine, f.OverlapLengthM, 0);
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
                            f.LocalCeilingOn = true;
                            aOn.Add(FieldRayMarch.Pixel(f, cam, place, kp, px, py, xi, new FieldRayMarch.Rule(), cOn));
                            f.LocalCeilingOn = false;
                            aOff.Add(FieldRayMarch.Pixel(f, cam, place, kp, px, py, xi, new FieldRayMarch.Rule(), cOff));
                            f.ClearFootSlope = FieldRayMarch.Footprint(kf, 1f);
                            aRef.Add(FineAlpha(f, cam, place, kf, px, py, xi, cRef));
                        }
                    // the reference must be fine everywhere: no ray may run into the N_max cap
                    if (cRef.CapHits > 0) fails.Add(view + " reference cap hits " + cRef.CapHits);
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
                    Console.WriteLine(view + ": " + aOn.Count + " rays; samples / marched ray: local ceiling on " + F(cOn.Samples / (double)Math.Max(cOn.MarchedRays, 1)) +
                                      ", off " + F(cOff.Samples / (double)Math.Max(cOff.MarchedRays, 1)) + ", fine reference " +
                                      F(cRef.Samples / (double)Math.Max(cRef.MarchedRays, 1)) + " (cap hits " + cRef.CapHits + "); skips " + F(cOn.SkipSteps / (double)Math.Max(cOn.Steps, 1)) + " vs " +
                                      F(cOff.SkipSteps / (double)Math.Max(cOff.Steps, 1)) + " of the steps; |alpha - reference| mean on " + F(mOn) + ", off " + F(mOff) +
                                      ", p99 on " + F(pOn) + ", off " + F(pOff));
                    if (!(mOn <= mOff + Tolerance)) fails.Add(view + " mean " + F(mOn) + " > " + F(mOff) + " + 1/255");
                    if (!(pOn <= pOff + Tolerance)) fails.Add(view + " p99 " + F(pOn) + " > " + F(pOff) + " + 1/255");
                }
            }
            finally
            {
                f.ClearFootSlope = slope0;
                f.LocalCeilingOn = on0;
            }
            Assert.AreEqual(0, fails.Count, string.Join("; ", fails));
        }
    }
}
