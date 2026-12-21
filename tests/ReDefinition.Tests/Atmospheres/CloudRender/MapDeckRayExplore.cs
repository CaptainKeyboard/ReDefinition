using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.BodyParameters;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.FieldQuery;
using ReDefinition.Atmospheres.MarchLibrary;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.CloudRender
{
    // S0 P04d, carried item D3-P05 "MAP DECK DEFECT CARRIED" (P05-CHECK re-check F1): the CPU twin along the two map pixel rays (854, 479)
    // and (854, 480) of the s0-march scene, inside the closed Sc deck, at the map footprint (w_f 6.84 km). A CPU emulation of
    // CloudMarch.cginc's MarchPixel / MarchSegment (same constants, same step rule, the variant-(i) query twin ProceduralQuery, P02's
    // CoverageMarch.Step, the STBN start offset of the pixel) prints per step: t, the sample's altitude, the step length and which bound set
    // it, c_vol, c_tex, k_in, r, the sheet's vertical fraction, c_i, d, m and T; then alpha over all 32 STBN slices for both pixels, and the
    // same with the floor capped by the vertical bound (the candidate fix). Explore: prints, asserts nothing about the defect.
    [TestClass]
    public class MapDeckRayExplore
    {
        private const double ShellTopStubM = 344.7;

        private static StubI1 stub;
        private static ProceduralField field;
        private static SpatioTemporalBlueNoise stbn;

        private static void Build()
        {
            if (field != null)
                return;
            ScaleSheet sheet = ScaleSheet.ForHomeBody(600000.0, 21549.425183089825, true, true, 101.324996948242,
                VerticalScaleVariant.WidthHorizontalSv30);
            double[] k =
            {
                240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
            };
            stub = StubI1.Paint(sheet, new SurfaceTemperatureProfile(k).ColumnAt(StubPlace.LatitudeDeg));
            field = ProceduralField.ForStub(stub, 128, 16384, 20000, 0x50345030u);
            stbn = SpatioTemporalBlueNoise.Generate(SpatioTemporalBlueNoise.DefaultSize, SpatioTemporalBlueNoise.DefaultSlices,
                SpatioTemporalBlueNoise.DefaultSigmaS, SpatioTemporalBlueNoise.DefaultSigmaT, 1);
        }

        // The scene's occupied region (S0MarchScene.Run).
        private static OccupiedRegion Region()
        {
            FieldMaps maps = field.Maps;
            PlaceFrame place = S0MarchPoses.Place;
            double bottom = Math.Min(stub.Cu.BaseM, stub.Sc.BaseM), top = Math.Max(stub.Cu.TopM, stub.Sc.TopM);
            double cx = maps.OriginXM + 0.5 * maps.Nx * maps.TexelM, cy = maps.OriginYM + 0.5 * maps.Ny * maps.TexelM;
            double clat, clon;
            StubPlace.FromLocal(cx, cy, out clat, out clon);
            double radius = Math.Sqrt(Math.Pow(0.5 * maps.Nx * maps.TexelM, 2) + Math.Pow(0.5 * maps.Ny * maps.TexelM, 2)) + 1000.0;
            return new OccupiedRegion(bottom, top, place.Point(clat, clon, 0.5 * (bottom + top)), radius, stub.HEffM);
        }

        // ---------------------------------------------------------------- CPU emulation of CloudMarch.cginc (float, the shader's order)

        private sealed class Twin
        {
            internal MarchConstants K;
            internal bool FloorCapped;      // candidate fix: the floor never exceeds the vertical bound (c)
            internal StringBuilder Log;

            private static float Dot(float[] a, float x, float y, float z)
            {
                return a[0] * x + a[1] * y + a[2] * z;
            }

            private float B(float dx, float dy, float dz)
            {
                return Dot(K.CamHi, dx, dy, dz) + Dot(K.CamLo, dx, dy, dz);
            }

            private bool Sphere(float dx, float dy, float dz, float b, float r, float c, out float t0, out float t1)
            {
                float qx = (K.CamHi[0] - b * dx) + K.CamLo[0], qy = (K.CamHi[1] - b * dy) + K.CamLo[1], qz = (K.CamHi[2] - b * dz) + K.CamLo[2];
                float disc = r * r - (qx * qx + qy * qy + qz * qz);
                t0 = 1e30f;
                t1 = -1e30f;
                if (disc < 0f) return false;
                float s = (float)Math.Sqrt(disc);
                float q = -(b + (b >= 0f ? s : -s));
                float ta = q, tb = q != 0f ? c / q : 0f;
                t0 = Math.Min(ta, tb);
                t1 = Math.Max(ta, tb);
                return true;
            }

            private float Altitude(float t, float b)
            {
                float num = K.ShellC[2] + t * (2f * b + t);
                float p2 = K.ShellR[2] * K.ShellR[2] + num;
                return num / ((float)Math.Sqrt(Math.Max(p2, 0f)) + K.ShellR[2]);
            }

            private float Footprint(float t)
            {
                float a = K.Footprint[2] * K.Footprint[0];
                return (a + (K.Footprint[1] - a) * K.Footprint[3]) * Math.Max(t, 0f);
            }

            private float FloorAt(float t, float m, float bC)
            {
                float f = StepAllocator.Floor(Footprint(t), m, K.Step[3]);
                return FloorCapped ? Math.Min(f, Math.Max(bC, K.Step[3])) : f;
            }

            internal struct Q
            {
                internal CoverageSample X;
                internal bool Any;
                internal float CTex, KIn, R, Fv, Z, WF;
            }

            private Q Query(float t, float dx, float dy, float dz, float b, float delta)
            {
                float x, y;
                K.StubChart(t, dx, dy, dz, out x, out y);
                float z = Altitude(t, b);
                float w = Footprint(t);
                float vx = dx * K.PlaceE[0] + dy * K.PlaceE[1] + dz * K.PlaceE[2];
                float vy = dx * K.PlaceN[0] + dy * K.PlaceN[1] + dz * K.PlaceN[2];
                float vz = dx * K.PlaceU[0] + dy * K.PlaceU[1] + dz * K.PlaceU[2];
                QueryResult q = field.Query.Sample(x, y, z, w, delta, vx, vy, vz, FieldMotion.Static);
                // Deck pixels: the partition lists Sc only (the Cu site query is not reached); a Cu part would need the lists (not here).
                CoverageSample s = ProceduralQuery.Combine(q, 0f, 0f);
                s.LPar = Math.Max(s.LPar, 1e-6f);
                s.Omega0 = 1f;
                var r = new Q { X = s, Any = s.CVol > 0f, Z = z, WF = w };
                if (q.Count > 0)
                {
                    GenusPart p = q.P0;
                    r.CTex = p.CTex;
                    r.KIn = p.KIn;
                    r.R = p.R;
                    r.Fv = p.CObj;
                    if (p.Kind == GenusKind.Sheet)
                    {
                        r.Fv =ProceduralQuery.VerticalFraction(z, stub.Sc.BaseM, stub.Sc.TopM, Math.Min(w, field.Query.VerticalFilterMaxM),
                            field.Query.GroundM);
                    }
                }
                return r;
            }

            // MarchPixel for internal pixel (px, py) with STBN value xi; returns alpha = 1 - T.
            internal float Pixel(int px, int py, float xi, out int samples)
            {
                samples = 0;
                float dx, dy, dz;
                K.Ray(px + 0.5f, py + 0.5f, out dx, out dy, out dz);
                float b = B(dx, dy, dz);
                float a0, a1;
                if (!Sphere(dx, dy, dz, b, K.ShellR[0], K.ShellC[0], out a0, out a1)) return 0f;
                float g0, g1;
                bool below = Sphere(dx, dy, dz, b, K.ShellR[1], K.ShellC[1], out g0, out g1);
                // Merged distance: the sea sphere (radius R) at map (the scaled-space depth x 6000 in the scene).
                float s0, s1;
                float merged = Sphere(dx, dy, dz, b, K.ShellR[2], K.ShellC[2], out s0, out s1) && s0 > 0f ? s0 : 1e30f;
                float bcx = K.Bounds[0], bcy = K.Bounds[1], bcz = K.Bounds[2];
                float bb = bcx * dx + bcy * dy + bcz * dz;
                float bd = K.Bounds[3] * K.Bounds[3] - ((bcx * bcx + bcy * bcy + bcz * bcz) - bb * bb);
                if (bd < 0f) return 0f;
                float bs = (float)Math.Sqrt(bd);
                float lo = Math.Max(bb - bs, 0f);
                float hi = Math.Min(bb + bs, merged);
                var s = CoverageMarchState.Start();
                float m = 0f, quiet = 0f, lStar = 1e30f, tLast = 0f, hLast = 0f;
                bool cloudBefore = false;
                float n = 0f;
                float sA = Math.Max(Math.Max(a0, 0f), lo);
                float sB = Math.Min(below ? g0 : a1, hi);
                if (below && g1 < 0f) sB = Math.Min(a1, hi);
                if (below && g0 < 0f && g1 >= 0f) sB = sA;
                if (Log != null)
                    Log.AppendLine("  segment 1: t " + sA.ToString("F1") + " .. " + sB.ToString("F1") + " (" + (sB - sA).ToString("F1") + " m), merged " +
                                   merged.ToString("F1") + ", xi " + xi.ToString("F4"));
                if (sB > sA)
                    Segment(ref s, ref m, ref quiet, ref lStar, ref tLast, ref hLast, ref cloudBefore, ref n, dx, dy, dz, b, sA, sB, xi);
                samples = (int)n;
                return 1f - CoverageMarch.ExpectedTransmittance(s);
            }

            private void Segment(ref CoverageMarchState s, ref float m, ref float quiet, ref float lStar, ref float tLast, ref float hLast,
                ref bool cloudBefore, ref float n, float dx, float dy, float dz, float b, float tA, float tB, float xi)
            {
                float t = tA;
                float pred = 1e30f;
                float nMax = K.Limits[0], tMin = K.Limits[1];
                int requeries = (int)K.Limits[2];
                float alphaMax = K.Step[0];
                while (t < tB && n < nMax)
                {
                    float pcx = (K.CamHi[0] + t * dx) + K.CamLo[0], pcy = (K.CamHi[1] + t * dy) + K.CamLo[1], pcz = (K.CamHi[2] + t * dz) + K.CamLo[2];
                    float cosZ = (dx * pcx + dy * pcy + dz * pcz) / (float)Math.Sqrt(Math.Max(pcx * pcx + pcy * pcy + pcz * pcz, 1f));
                    float w = Footprint(t);
                    float bB = K.Step[1] * w;
                    float bC = K.Step[2] / Math.Max(Math.Abs(cosZ), 1e-3f);
                    float geo = Math.Min(bB, bC);
                    float dl0 = Math.Min(Math.Min(geo, pred), tB - t);
                    float fl = Math.Min(FloorAt(t, m, bC), tB - t);
                    float dl = Math.Max(dl0, fl);
                    string which = fl > dl0 ? "floor" : (Math.Min(geo, pred) <= tB - t ? (pred < geo ? "a(pred)" : (bB <= bC ? "b" : "c")) : "end");
                    float ts = t + xi * dl;
                    Q x = Query(ts, dx, dy, dz, b, dl);
                    n += 1f;
                    int rq = 0;
                    if (x.Any)
                    {
                        for (int k = 0; k < requeries; k++)
                        {
                            float lo = Math.Min(FloorAt(t, m, bC), dl);
                            float bound = Math.Max(StepAllocator.OpacityBound(x.X, lo, dl, alphaMax), lo);
                            if (bound >= 0.999f * dl || n >= nMax) break;
                            dl = bound;
                            which = "a(requery)";
                            ts = t + xi * dl;
                            x = Query(ts, dx, dy, dz, b, dl);
                            n += 1f;
                            rq++;
                            if (!x.Any) break;
                        }
                    }
                    float h = Altitude(ts, b);
                    float mBefore = m;
                    float ci = 0f, d = 0f;
                    if (x.Any)
                    {
                        float alpha = 1f;
                        if (cloudBefore)
                        {
                            float dt = ts - tLast, dz2 = h - hLast;
                            float dxPerp = (float)Math.Sqrt(Math.Max(dt * dt - dz2 * dz2, 0f));
                            alpha = CoverageMarch.OverlapAlpha(dz2, K.Overlap[0], dxPerp, x.X.LPar);
                        }
                        CoverageStepResult r = CoverageMarch.Step(ref s, x.X, dl, alpha, new MarchRgb(1f, 1f, 1f), ContinuousMedia.None);
                        ci = r.Ci;
                        d = r.D;
                        m += r.Ci * r.D;
                        if (x.X.K > 0f) lStar = 1f / ((1f - 0.85f) * x.X.K);
                        tLast = ts;
                        hLast = h;
                        cloudBefore = true;
                    }
                    float md = m - mBefore;
                    if (md < 0.01f)
                    {
                        quiet += dl;
                        if (quiet >= 0.5f * lStar)
                        {
                            m = 0f;
                            quiet = 0f;
                        }
                    }
                    else
                        quiet = 0f;
                    float T = CoverageMarch.ExpectedTransmittance(s);
                    if (Log != null)
                        Log.AppendLine("  t " + t.ToString("F1") + " dl " + dl.ToString("F2") + " [" + which + ", req " + rq + "] sample z " + x.Z.ToString("F2") +
                                       " m (w_f " + x.WF.ToString("F0") + "): c_vol " + x.X.CVol.ToString("F4") + " c_tex " + x.CTex.ToString("F4") +
                                       " k_in " + x.KIn.ToString("F5") + " r " + x.R.ToString("F3") + " fv " + x.Fv.ToString("F3") + " -> c_i " +
                                       ci.ToString("F4") + " d " + d.ToString("F3") + " m " + m.ToString("F3") + " T " + T.ToString("F4"));
                    t += dl;
                    float flNext = FloorAt(t, m, bC);
                    pred = x.Any ? Math.Max(StepAllocator.OpacityBound(x.X, Math.Min(flNext, geo), geo, alphaMax), flNext) : 1e30f;
                    if (T < tMin) return;
                }
                if (t < tB && CoverageMarch.ExpectedTransmittance(s) >= tMin)
                {
                    float dl = tB - t;
                    float ts = t + xi * dl;
                    Q x = Query(ts, dx, dy, dz, b, dl);
                    n += 1f;
                    if (x.Any)
                        CoverageMarch.Step(ref s, x.X, dl, 1f, new MarchRgb(1f, 1f, 1f), ContinuousMedia.None);
                    if (Log != null) Log.AppendLine("  CAP remainder dl " + dl.ToString("F1"));
                }
            }
        }

        [TestMethod, TestCategory("Explore")]
        public void TheMapDeckPixelRays()
        {
            Build();
            MarchCamera cam = S0MarchPoses.Pose("map", ShellTopStubM);
            OccupiedRegion region = Region();
            var settings = new MarchSettings();
            float lv = CoverUnion.DecorrelationLengthM(stub.Sheet);
            MarchConstants k = MarchConstants.Build(cam, S0MarchPoses.DisplayHeight, S0MarchPoses.Place, region, settings, lv, 0);
            Console.WriteLine("map: shell " + k.ShellBottomM.ToString("F2") + " .. " + k.ShellTopM.ToString("F2") + " m, h_cell " + k.Step[2].ToString("F2") +
                              " m, theta_disp " + k.Footprint[0].ToString("E4") + ", L_v " + lv.ToString("F1") + " m, deck " + stub.Sc.BaseM.ToString("F1") + " .. " +
                              stub.Sc.TopM.ToString("F1") + " m, Cu " + stub.Cu.BaseM.ToString("F1") + " .. " + stub.Cu.TopM.ToString("F1") +
                              " m, vertical filter max " + field.Query.VerticalFilterMaxM.ToString("F2") + " m");
            foreach (int py in new[] { 479, 480 })
            {
                // where the pixel centre ray meets the deck's mid height (double reference)
                Double3 d = cam.Ray(854.5, py + 0.5);
                double r = StubPlace.HomeRadiusM + 0.5 * (stub.Sc.BaseM + stub.Sc.TopM);
                double bq = Double3.Dot(cam.Position, d), cq = Double3.Dot(cam.Position, cam.Position) - r * r;
                double tq = -bq - Math.Sqrt(bq * bq - cq);
                double cx, cy, cz;
                S0MarchPoses.Place.Chart(cam.Position + d * tq, out cx, out cy, out cz);
                Console.WriteLine();
                Console.WriteLine("pixel (854, " + py + "): deck mid-height point x " + cx.ToString("F0") + " m, y " + cy.ToString("F0") + " m, t " +
                                  tq.ToString("F0") + " m");
                foreach (bool capped in new[] { false, true })
                {
                    var twin = new Twin { K = k, FloorCapped = capped, Log = new StringBuilder() };
                    float xi0 = stbn.At(854 % 64, py % 64, 0);
                    int n;
                    float a = twin.Pixel(854, py, xi0, out n);
                    Console.WriteLine((capped ? " CANDIDATE floor <= vertical bound" : " PRODUCT rule") + ", STBN slice 0: alpha " + a.ToString("F4") +
                                      ", samples " + n);
                    Console.Write(twin.Log.ToString());
                    var alphas = new List<float>();
                    for (int slice = 0; slice < SpatioTemporalBlueNoise.DefaultSlices; slice++)
                    {
                        var t2 = new Twin { K = k, FloorCapped = capped };
                        int n2;
                        alphas.Add(t2.Pixel(854, py, stbn.At(854 % 64, py % 64, slice), out n2));
                    }
                    alphas.Sort();
                    Console.WriteLine("  over 32 STBN slices: alpha min " + alphas[0].ToString("F4") + ", median " + alphas[16].ToString("F4") + ", max " +
                                      alphas[31].ToString("F4"));
                }
            }

            // Deck points 5.65 km off the centre line at the map footprint (the CPU test F1 asks for): the query alone, through the deck.
            Console.WriteLine();
            foreach (float y in new[] { -5650f, 0f, 5650f })
            {
                var sb = new StringBuilder("query at x 11300, y " + y + ", w_f 6840:");
                for (float z = stub.Sc.BaseM - 30f; z <= stub.Sc.TopM + 30f; z += 15f)
                {
                    QueryResult q = field.Query.Sample(11300f, y, z, 6840f, 47.3f, 0f, 0f, -1f, FieldMotion.Static);
                    CoverageSample s = ProceduralQuery.Combine(q, 0f, 0f);
                    sb.Append(" z" + z.ToString("F0") + ": c " + s.CVol.ToString("F3") + " k " + s.K.ToString("F4") + " r " + s.R.ToString("F2") + ";");
                }
                Console.WriteLine(sb.ToString());
            }
        }
    }
}
