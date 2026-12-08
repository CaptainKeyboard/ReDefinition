using System;
using System.Globalization;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // S0 FS7 (4): the clear-air radius of the dome N inside cloudy map cells, the entry cap, the march's sample counts.
    [TestClass]
    public class Fs7ClearAirTests
    {
        private static string F(double v)
        {
            return v.ToString("0.0000", CultureInfo.InvariantCulture);
        }

        private static DensityFieldSlice Field { get { return DensityFieldSliceTests.Field; } }

        private static float U(Random r, float lo, float hi)
        {
            return lo + (float)r.NextDouble() * (hi - lo);
        }

        // THE CLEAR DISTANCE OF THE DOME N HOLDS NO CLOUD (COST F1): random clear samples (the Cu field, the high-cover region and the deck,
        // heights from below the lowest base to above the highest top, random rays, steps and footprints, the march's footprint growth), 12
        // points per sample inside the proven distance (8 in random directions, 4 along the ray), each evaluated at the fine footprint (0.05 m,
        // no step), at the sample's own footprint and step, and at the footprint the march has there (w + slope x distance). Any c > 0 is a
        // violation (no threshold). Also printed: how many in-layer clear samples the dome ceiling proves.
        [TestMethod]
        public void TheClearDistanceHoldsNoCloudAtTheMarchAndFineFootprints()
        {
            DensityFieldSlice f = Field;
            float slope0 = f.ClearFootSlope;
            const float slope = 0.002f;
            f.ClearFootSlope = slope;
            var r = new Random(41);
            int proven = 0, inLayer = 0, inLayerProven = 0, violated = 0, checks = 0;
            double sumR = 0;
            float bot = Math.Min(f.Types[0].BaseM - DensityFieldSlice.LumpClamp * f.Types[0].BaseLumpM, f.Types[1].BaseM - DensityFieldSlice.LumpClamp * f.Types[1].BaseLumpM);
            float top = Math.Max(f.Types[0].TopM, f.Types[1].TopM);
            try
            {
                foreach (float w in new[] { 0.5f, 2f, 8f, 32f, 128f })
                {
                    for (int i = 0; i < 6000; i++)
                    {
                        int region = i % 3;
                        float x = region == 0 ? U(r, -6000f, 6000f) : (region == 1 ? U(r, 6000f, 18000f) : U(r, 30000f, 50000f));
                        float y = region == 0 ? U(r, -6000f, 6000f) : (region == 1 ? U(r, 0f, 12000f) : U(r, -14000f, 2000f));
                        float z = U(r, bot - 20f, top + 20f);
                        double va = r.NextDouble() * 2 * Math.PI, vcz = 2 * r.NextDouble() - 1, vsz = Math.Sqrt(1 - vcz * vcz);
                        float vx = (float)(vsz * Math.Cos(va)), vy = (float)(vsz * Math.Sin(va)), vz = (float)vcz;
                        float delta = new[] { 0f, 6f, 4f * w }[r.Next(3)];
                        float clear;
                        CoverageSample s = f.Sample(x, y, z, w, delta, vx, vy, vz, 0f, out clear);
                        if (s.CVol > 0f) continue;
                        bool layer = z > bot && z < top;
                        if (layer) inLayer++;
                        if (!(clear > 0f)) continue;
                        proven++;
                        if (layer) inLayerProven++;
                        sumR += clear;
                        for (int k = 0; k < 12; k++)
                        {
                            float d = (float)(r.NextDouble() * clear * 0.999);
                            float dx, dy, dz;
                            if (k < 8)
                            {
                                double a = r.NextDouble() * 2 * Math.PI, cz = 2 * r.NextDouble() - 1, sz = Math.Sqrt(1 - cz * cz);
                                dx = (float)(sz * Math.Cos(a));
                                dy = (float)(sz * Math.Sin(a));
                                dz = (float)cz;
                            }
                            else
                            {
                                dx = vx;
                                dy = vy;
                                dz = vz;
                            }
                            float qx = x + d * dx, qy = y + d * dy, qz = z + d * dz, c2;
                            foreach (var fp in new[] { new[] { 0.05f, 0f }, new[] { w, delta }, new[] { w + slope * d, delta } })
                            {
                                checks++;
                                CoverageSample s2 = f.Sample(qx, qy, qz, fp[0], fp[1], vx, vy, vz, 0f, out c2);
                                if (s2.CVol > 0f)
                                {
                                    violated++;
                                    if (violated <= 10)
                                        Console.WriteLine("violation w " + F(w) + " at w " + F(fp[0]) + " z " + F(z) + " r " + F(clear) + " d " + F(d) + " c " + F(s2.CVol));
                                }
                            }
                        }
                    }
                }
            }
            finally
            {
                f.ClearFootSlope = slope0;
            }
            Console.WriteLine("clear samples with a proven distance " + proven + ", mean " + F(proven > 0 ? sumR / proven : 0) + " m; in the layer " +
                              inLayerProven + " of " + inLayer + " clear samples proven; " + checks + " checks, violations " + violated);
            Assert.IsTrue(inLayerProven > 100, "the bound proves clear air inside the layer");
            Assert.AreEqual(0, violated, "no cloud inside a proven clear distance");
        }

        // THE MARCH'S COUNTS PER RAY ON THE CPU (FieldRayMarch, the scene's product settings): FS6's clear distance and no entry cap, the dome
        // ceiling, the ceiling with the entry cap; every 24th pixel of the views. Printed: samples per marched ray, floor-set steps, skips,
        // entry caps, re-queries per ray, N_max hits, the mean alpha and the mean |d alpha| against the FS6 rule.
        [TestMethod, TestCategory("Explore")]
        public void ExploreMarchCountsPerRay()
        {
            DensityFieldSlice f = Field;
            float slope0 = f.ClearFootSlope;
            var settings = new ReDefinition.Atmospheres.CloudRender.MarchSettings { MinStepM = 1.5f, ClearFloorM = 6f, CapSamples = 8f, NMax = 256f, Requeries = 1f };
            ReDefinition.Atmospheres.CloudRender.PlaceFrame place = ReDefinition.Atmospheres.CloudRender.S0MarchPoses.Place;
            double bottom = Math.Min(f.Types[0].BaseM, f.Types[1].BaseM), top = Math.Max(f.Types[0].TopM, f.Types[1].TopM);
            var region = new ReDefinition.Atmospheres.CloudRender.OccupiedRegion(bottom, top,
                place.Point(ReDefinition.Atmospheres.Sites.StubPlace.LatitudeDeg, ReDefinition.Atmospheres.Sites.StubPlace.LongitudeDeg, 0.5 * (bottom + top)),
                Math.Sqrt(2.0) * 0.5 * f.Map.Nx * f.Map.TexelM, f.GroundM);
            var rules = new[]
            {
                new FieldRayMarch.Rule { Ceiling = false }, new FieldRayMarch.Rule { Ceiling = true },
            };
            string[] names = { "fs6 rule", "ceiling" };
            try
            {
                foreach (string view in new[] { "ground_up", "near_side", "low_above", "flight_3km", "orbit_nadir" })
                {
                    ReDefinition.Atmospheres.CloudRender.MarchCamera cam = FieldSlicePoses.Pose(view, top);
                    ReDefinition.Atmospheres.CloudRender.MarchConstants k = ReDefinition.Atmospheres.CloudRender.MarchConstants.Build(cam,
                        ReDefinition.Atmospheres.CloudRender.S0MarchPoses.DisplayHeight, place, region, settings, f.OverlapLengthM, 0);
                    f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
                    var alpha0 = new System.Collections.Generic.List<float>();
                    for (int ri = 0; ri < rules.Length; ri++)
                    {
                        var c = new FieldRayMarch.Counts();
                        double dAlpha = 0;
                        int n = 0;
                        for (int py = 12; py < cam.Height; py += 24)
                            for (int px = 12; px < cam.Width; px += 24)
                            {
                                float xi = (float)((0.5 + 0.6180339887 * px + 0.7548776662 * py) % 1.0);
                                float a = FieldRayMarch.Pixel(f, cam, place, k, px, py, xi, rules[ri], c);
                                if (ri == 0) alpha0.Add(a);
                                else dAlpha += Math.Abs(a - alpha0[n]);
                                n++;
                            }
                        double m = Math.Max(c.MarchedRays, 1), st = Math.Max(c.Steps, 1);
                        Console.WriteLine(view + " " + names[ri] + ": samples / ray " + F(c.Samples / m) + ", floor steps " + F(c.FloorSteps / st) +
                                          ", skips " + F(c.SkipSteps / st) + ", re-queries / ray " + F(c.Requeries / m) + " (after a clear sample " + F(c.RequeriesAfterClear / m) + "), steps after a clear sample " +
                                          F(c.StepsAfterClear / st) +
                                          ", N_max hits " + F(c.CapHits / m) + ", mean alpha " + F(c.Alpha / m) + (ri > 0 ? ", mean |d alpha| " + F(dAlpha / n) : ""));
                    }
                }
            }
            finally
            {
                f.ClearFootSlope = slope0;
            }
        }

        [TestMethod, TestCategory("Explore")]
        public void ExploreClearAirScales()
        {
            DensityFieldSlice f = Field;
            FootprintField ff = f.Foot;
            Console.WriteLine("foot period " + F(ff.PeriodM) + " texel " + F(ff.TexelM) + " grid " + F(ff.GridM) + " GradMax " + F(ff.GradMax) +
                              " GMean0 " + F(ff.GMean0) + " chord factor " + F(ff.ChordFactorM));
            foreach (FieldType t in f.Types)
                Console.WriteLine(t.Name + ": base " + F(t.BaseM) + " top " + F(t.TopM) + " lump " + F(t.BaseLumpM) + " band " + F(t.BandM) + " FS " +
                                  F(t.FootScale) + " amp " + F(t.BillowAmp) + " fill " + F(t.TopFill) + " topLo " + F(t.TopLo) + " topGain " +
                                  F(t.TopGain) + " rC(0.3) " + F(DensityFieldSlice.RimM(t, 0.3f)) + " rC(0.7) " + F(DensityFieldSlice.RimM(t, 0.7f)) +
                                  " rC(0.95) " + F(DensityFieldSlice.RimM(t, 0.95f)) + " rCmax " + F(t.RimMaxM) + " near limit w " +
                                  F(0.5f * ff.TexelM / t.FootScale));
            // the largest bilinear slope of the decoded R channel per level (per field metre)
            for (int lev = 0; lev < 3; lev++)
            {
                int n = ff.LevelSize(lev);
                ushort[] m = ff.Mips[lev];
                float texel = ff.PeriodM / n;
                double worst = 0, sum = 0;
                for (int j = 0; j < n; j++)
                    for (int i = 0; i < n; i++)
                    {
                        float v00 = Dec(m, n, i, j), v10 = Dec(m, n, i + 1, j), v01 = Dec(m, n, i, j + 1), v11 = Dec(m, n, i + 1, j + 1);
                        float dx = Math.Max(Math.Abs(v10 - v00), Math.Abs(v11 - v01)), dy = Math.Max(Math.Abs(v01 - v00), Math.Abs(v11 - v10));
                        double gr = Math.Sqrt(dx * dx + dy * dy) / texel;
                        worst = Math.Max(worst, gr);
                        sum += gr;
                    }
                Console.WriteLine("level " + lev + " slope max " + F(worst) + " mean " + F(sum / ((double)n * n)) + " var " + F(ff.GVariance[lev]));
            }
        }

        // The horizontal cloud-free radius of clear near samples in the Cu layer of the ground_up area (rings of 16 points, 2 m steps, at the
        // sample's height and +-8 m): what any horizontal skip can reach at most.
        [TestMethod, TestCategory("Explore")]
        public void ExploreTrueClearRadius()
        {
            DensityFieldSlice f = Field;
            FieldType t = f.Types[0];
            var r = new Random(5);
            var radii = new System.Collections.Generic.List<float>();
            int clearN = 0, total = 0;
            float clear;
            while (radii.Count < 600)
            {
                float x = U(r, -3000f, 3000f), y = U(r, -2000f, 4000f), z = U(r, t.BaseM, t.TopM);
                total++;
                if (f.Sample(x, y, z, 0.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0f) continue;
                clearN++;
                float rad = 0f;
                for (float d = 2f; d <= 200f; d += 2f)
                {
                    bool hit = false;
                    for (int k = 0; k < 16 && !hit; k++)
                    {
                        double a = 2 * Math.PI * k / 16;
                        for (int dz = -1; dz <= 1 && !hit; dz++)
                            hit = f.Sample(x + d * (float)Math.Cos(a), y + d * (float)Math.Sin(a), z + 8f * dz, 0.5f, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0f;
                    }
                    if (hit) break;
                    rad = d;
                }
                radii.Add(rad);
            }
            radii.Sort();
            Console.WriteLine("clear share in the layer " + F(clearN / (double)total) + "; true horizontal clear radius p10 " + F(radii[60]) + " p25 " +
                              F(radii[150]) + " p50 " + F(radii[300]) + " p75 " + F(radii[450]) + " p90 " + F(radii[540]) + " (m)");
        }

        // The dome's normalised distance at (xv, hv) for rim rC and semi-height s (DensityFieldSlice.Dome's q).
        private static float DomeQ(float xv, float hv, float rC, float s)
        {
            float fr = (float)Math.Sqrt(xv * xv + hv * hv);
            float gx = xv / rC, gz = hv / s;
            float gn = (float)Math.Sqrt(gx * gx + gz * gz);
            return gn > 1e-12f ? (1f - fr) * fr / gn : s;
        }

        // Prototype: where the clear near samples of the Cu layer stand (above every dome the cell's covers allow / beside sets) and what an
        // ideal cell ceiling would prove.
        [TestMethod, TestCategory("Explore")]
        public void ExploreClearAirBoundsPrototype()
        {
            DensityFieldSlice f = Field;
            FieldType t = f.Types[0];
            var r = new Random(5);
            int n = 0, aboveCeil = 0;
            double gain = 0;
            float clear;
            var fp = new float[4];
            float bb = 0.7535f, w = 0.5f;
            while (n < 2000)
            {
                float x = U(r, -3000f, 3000f), y = U(r, -2000f, 4000f), z = U(r, t.BaseM, t.TopM);
                if (f.Sample(x, y, z, w, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0f) continue;
                n++;
                float cuMax, scMax, edge;
                f.Map.CellBound(x, y, out cuMax, out scMax, out edge);
                // ideal cell ceiling: the highest h above the base where some xv in [0, 3] gives D > -1/2 at the largest billow, over the
                // cover range [0.02, cuMax], the lift range and the lump range
                float best = float.MinValue;
                for (float fc = 0.02f; fc <= cuMax + 1e-4f; fc += 0.02f)
                {
                    float rC = DensityFieldSlice.RimM(t, fc);
                    for (int li = -1; li <= 1; li += 2)
                    for (int ai = -1; ai <= 1; ai += 2)
                    {
                        float baseM = t.BaseM + t.BaseLumpM * 2.5f * ai;
                        float s = Math.Max(DensityFieldSlice.TopShare(t, fc, 2f * li) * t.TopFill * (t.TopM - baseM), 1f);
                        float amp = t.BillowAmp * s * bb;
                        for (float h = t.TopM - baseM; h > best - baseM; h -= 1f)
                        {
                            bool cloud = false;
                            for (float xv = 0f; xv <= 3f && !cloud; xv += 0.05f)
                            {
                                float q = DomeQ(xv, h / s, rC, s);
                                cloud = q + amp > -0.5f * 1.5f * t.BandM;
                            }
                            if (cloud)
                            {
                                best = Math.Max(best, baseM + h);
                                break;
                            }
                        }
                    }
                }
                if (z > best)
                {
                    aboveCeil++;
                    gain += z - best;
                }
            }
            Console.WriteLine("clear near samples " + n + ": above the ideal cell ceiling " + F(aboveCeil / (double)n) + ", mean height above it " +
                              F(aboveCeil > 0 ? gain / aboveCeil : 0) + " m");
            // the horizontal Lipschitz radius with OPTIMISTIC constants (L_e 0.25 / m, the G channel constant over the ball):
            // r_h = (-e - G FS X) / L_e, X = (A s + bn / 2) max(1, rC / s) at the sample's own s, rC
            var r2 = new Random(7);
            int m = 0, over6 = 0;
            double sum = 0;
            while (m < 2000)
            {
                float x = U(r2, -3000f, 3000f), y = U(r2, -2000f, 4000f), z = U(r2, t.BaseM, t.TopM);
                if (f.Sample(x, y, z, w, 0f, 0f, 0f, 1f, 0f, out clear).CVol > 0f) continue;
                m++;
                var map = new float[4];
                f.Map.Sample(x, y, map);
                float cuMax, scMax, edge;
                f.Map.CellBound(x, y, out cuMax, out scMax, out edge);
                f.FootAt(t, x, y, w, fp);
                float baseM, s, rC, ex, q, nh, nv, ramp;
                f.Dome(t, map[0], fp, z, out baseM, out s, out rC, out ex, out q, out nh, out nv, out ramp);
                float e = FootprintField.NormalQuantile(cuMax) - fp[0];
                float xx = (t.BillowAmp * bb * s + 0.75f * t.BandM) * Math.Max(1f, rC / s);
                float rh = Math.Max(0f, (-e - fp[1] * t.FootScale * xx) / 0.25f);
                sum += rh;
                if (rh > 6f) over6++;
            }
            Console.WriteLine("optimistic horizontal radius: mean " + F(sum / m) + " m, share above 6 m " + F(over6 / (double)m));
        }

        // b*(rho, beta): the highest normalised height (units of s) where some xv in [0, 3] has the dome distance above -beta s, rho = rC / s.
        [TestMethod, TestCategory("Explore")]
        public void ExploreCeilingFunction()
        {
            foreach (float rho in new[] { 0.05f, 0.1f, 0.2f, 0.3f, 0.5f, 0.7f, 1f })
            {
                string line = "rho " + F(rho) + ":";
                foreach (float beta in new[] { 0.02f, 0.05f, 0.1f, 0.2f, 0.4f, 0.8f, 1.6f })
                {
                    double bStar = 1.0;
                    for (double b = 1.0; b < 10.0; b += 0.0005)
                    {
                        double mn = double.MaxValue;
                        for (double a = 0; a <= 3.0; a += 0.0005)
                        {
                            double fr = Math.Sqrt(a * a + b * b), gn = Math.Sqrt(a * a / (rho * rho) + b * b);
                            mn = Math.Min(mn, (fr - 1) * fr / gn);
                        }
                        if (mn >= beta) break;
                        bStar = b;
                    }
                    line += " " + F(bStar) + " (" + F((bStar - 1) / beta) + ")";
                }
                Console.WriteLine(line);
            }
        }

        // Prints DomeCeiling.Table as C# and HLSL literals.
        [TestMethod, TestCategory("Explore")]
        public void GenerateTheCeilingTable()
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 1; i <= DomeCeiling.RhoNodes; i++)
            {
                for (int j = 0; j <= DomeCeiling.BetaNodes; j++)
                {
                    double v = DomeCeiling.Exact(i / (double)DomeCeiling.RhoNodes, j / (double)DomeCeiling.BetaNodes);
                    sb.Append(Math.Ceiling(v * 1e4) / 1e4 >= DomeCeiling.None ? "10000" : (Math.Ceiling(v * 1e4) / 1e4).ToString("0.0000", CultureInfo.InvariantCulture));
                    sb.Append(j < DomeCeiling.BetaNodes ? "f, " : "f,");
                }
                sb.AppendLine();
            }
            Console.WriteLine(sb.ToString());
        }

        private static float Dec(ushort[] m, int n, int i, int j)
        {
            i = ((i % n) + n) % n;
            j = ((j % n) + n) % n;
            return FootprintField.DecodeSigned(FootprintField.Decode(m[(j * n + i) * FootprintField.Channels]));
        }
    }
}
