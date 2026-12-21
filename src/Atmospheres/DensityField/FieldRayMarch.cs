using System;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Atmospheres.DensityField
{
    // THE PRODUCT MARCH OF ONE PIXEL ON THE CPU (twin of CloudMarchLoop.cginc's MARCH_ONE_SITE loop for the dome N; the field's sample is
    // DensityFieldSlice.Sample, the light the flat J). Geometry in double (the camera ray, the chart through PlaceFrame.Chart, the shell
    // spheres), the march state in float as the shader. Used to count samples, floor steps, re-queries, skips and entry caps per ray; it is
    // not a parity twin of the GPU's rounding.
    //
    // Per segment of the ray inside the shell (before / after the bottom sphere, clipped by the occupied region's sphere and the ground):
    //   step dl = max(min(geo, pred, t_end - t), floor), geo = min(c_step w, h_cell / |cos zenith|), floor = MarchFloor, after a clear sample
    //   at least the clear-air floor; the sample at t + xi dl; a cloudy step whose opacity exceeds kappa alpha_max is shortened to the
    //   closed-form bound and queried again (t not advanced; at most Requeries); after the step t = max(t + dl, ts + clear distance);
    //   pred = the opacity bound of a cloudy sample, none after a clear sample; N_max ends the loop and the remainder is integrated in
    //   CapSamples equal steps.
    internal static class FieldRayMarch
    {
        internal sealed class Rule
        {
            // the scene's product settings (FieldScene.Fs3Settings, SetRequery(true))
            internal float RequeryKappa = FieldColumnUnion.RequeryOvershootKappa;
            // measurement: false takes the slab-only clear distance (the FS6 rule) instead of the sample's (with the dome ceiling)
            internal bool Ceiling = true;
            // FS11 (A) CPU pictures: the light J of a cloudy sample at the chart point (x, y, z) for the footprint w_F and the local ray v (grey,
            // per unit sigma_s; FieldLight's estimator); null = the flat J. J is reused within max(ReuseM, 2 w_F) along the ray, as the shader's
            // FieldLightPrepare.
            internal Func<float, float, float, float, float, float, float, float> LightJ;
            internal float ReuseM = FieldLight.ReuseM;
            // the footprint factor of the reuse distance (max(ReuseM, ReuseFoot w_F); the shader's 2; FS12 (5b) measurement: 0 with ReuseM 0 =
            // a new J at every lit sample, the reference)
            internal float ReuseFoot = 2f;
            // FS18 (1) the weight-based reuse (FieldCost.ReuseByWeight): false = reuse by distance only (FS17)
            internal bool WeightReuse = true;
            // FS11 (D) MEASUREMENT: > 0 replaces a clear sample's clear distance by the PERFECT in-layer skip: the ray scanned ahead at this
            // spacing (each point queried at its own footprint for a step of the clear-air floor) to the first point with c > 0, minus one
            // spacing, capped at DensityFieldSlice.ClearMaxM (the shader's cap); the largest skip any sound clear distance could give (the
            // upper bound of a slope-bound skip's saving).
            internal float OracleStepM;
            // FS11 (d) MEASUREMENT: checks every skip that starts in an empty map cell (no cover of any genus over its four texels, or the
            // field's MeasureEmpty): the skipped span's true chart points (every CheckStepM) must stay in that cell (Counts.EmptySkips,
            // EmptySkipViolations).
            internal bool CheckEmptySkips;
            internal float CheckStepM = 2f;
            // FS17 (3) MEASUREMENT: > 0 checks every clear skip's span at this spacing (CheckSkip)
            internal float CheckSkipStepM;
            // MEASUREMENT (S0 P20 R3 descent fix, P20TopBoundTests): every kept march sample of the step phase as { ts, dl, c_vol } in march
            // order; null = no log
            internal System.Collections.Generic.List<float[]> Log;
            // GF-V8 MEASUREMENT: false = the horizontal overlap over L_par alone (before GF-V8); true = max(L_par, w) (HorizontalOverlapM)
            internal bool FootprintOverlap = true;
            // GF-V8b MEASUREMENT: non-null replaces the horizontal overlap length of a cloudy sample by Horizontal(x, w, W) (the sample, its
            // footprint, its body width DensityFieldSlice.LastBodyWidthM); null = the product's HorizontalOverlapM
            internal Func<CoverageSample, float, float, float> Horizontal;
        }

        internal sealed class Counts
        {
            internal long Rays, MarchedRays, Samples, Requeries, RequeriesAfterClear, Steps, StepsAfterClear, FloorSteps, SkipSteps, CapSteps, CapHits;
            internal long EmptySkips, EmptySkipViolations, SkipChecks, SkipViolations;
            internal double Alpha;

            internal void Add(Counts o)
            {
                SkipChecks += o.SkipChecks;
                SkipViolations += o.SkipViolations;
                EmptySkips += o.EmptySkips;
                EmptySkipViolations += o.EmptySkipViolations;
                Rays += o.Rays;
                MarchedRays += o.MarchedRays;
                Samples += o.Samples;
                Requeries += o.Requeries;
                RequeriesAfterClear += o.RequeriesAfterClear;
                Steps += o.Steps;
                StepsAfterClear += o.StepsAfterClear;
                FloorSteps += o.FloorSteps;
                SkipSteps += o.SkipSteps;
                CapSteps += o.CapSteps;
                CapHits += o.CapHits;
                Alpha += o.Alpha;
            }
        }

        private const float Far = 1e30f, MarchG = 0.85f, EntryM = 0.3f, ExitMd = 0.01f;

        // The march of the ray through internal pixel (px, py) + 0.5 with the STBN offset xi; adds its counts to c.
        internal static float Pixel(DensityFieldSlice f, MarchCamera cam, PlaceFrame place, MarchConstants k, float px, float py, float xi, Rule rule,
            Counts c)
        {
            float lum;
            return Pixel(f, cam, place, k, px, py, xi, rule, c, out lum);
        }

        // The same with the pixel's radiance L (grey; premultiplied, the march's L) beside its alpha (FS11 (A) CPU pictures). px, py may carry a
        // sub-pixel offset (the frame's jitter).
        internal static float Pixel(DensityFieldSlice f, MarchCamera cam, PlaceFrame place, MarchConstants k, float px, float py, float xi, Rule rule,
            Counts c, out float lum)
        {
            // FS13 (5) the near tap's stratified jitter: frac(xi + 1/2) of the pixel's STBN value (GPU CloudMarchLoop.cginc g_fsTapXi); back to
            // 1/2 (no jitter) after the pixel, so direct light calls (the light gate's twin, the tests) see the fixed points
            FieldLight.TapXi = FieldLight.TapJitterOn ? xi + 0.5f - (float)Math.Floor(xi + 0.5f) : 0.5f;
            // S0 P17 fix round: the flat shell top for the field's step above the lifted layer (twin: the shader's _MarchShellR.x - .z)
            f.LiftShellTopM = k.ShellR[0] - k.ShellR[2];
            try
            {
                return PixelCore(f, cam, place, k, px, py, xi, rule, c, out lum);
            }
            finally
            {
                FieldLight.TapXi = 0.5f;
                f.LiftShellTopM = float.PositiveInfinity;
            }
        }

        // D-GF-88 THE FIELD'S OWN OPACITY OVER A RING (S0Probe's in-game twin; the same loop as the weather player's gf-v8c twin on branch
        // v8c-ab, GfV8cScene, which still carries its own copy until that branch is merged and switched to this): rays
        // points uniform over the disc of radius rPx about (cx, cy) (camera pixel coordinates, y up; the point is the ray's, Pixel adds no
        // further half pixel), each with its own STBN offset, all from System.Random(seed) in the order rho, phi, xi; the mean of Pixel's
        // alpha (1 - the coverage march's expected transmittance) under the product rule. The clear-air foot slope of the frame
        // (Footprint(k, 1)) is set for the march and put back after. NaN for no rays.
        internal static double RingOpacity(DensityFieldSlice f, MarchCamera cam, PlaceFrame place, MarchConstants k, double cx, double cy, double rPx,
            int rays, int seed, Counts counts)
        {
            if (rays <= 0) return double.NaN;
            var rng = new Random(seed);
            var rule = new Rule();
            float slope = f.ClearFootSlope;
            f.ClearFootSlope = Footprint(k, 1f);
            double sum = 0.0;
            try
            {
                for (int i = 0; i < rays; i++)
                {
                    double rho = rPx * Math.Sqrt(rng.NextDouble()), phi = 2.0 * Math.PI * rng.NextDouble();
                    float px = (float)(cx + rho * Math.Cos(phi) - 0.5), py = (float)(cy + rho * Math.Sin(phi) - 0.5);
                    sum += Pixel(f, cam, place, k, px, py, (float)rng.NextDouble(), rule, counts);
                }
            }
            finally
            {
                f.ClearFootSlope = slope;
            }
            return sum / rays;
        }

        private static float PixelCore(DensityFieldSlice f, MarchCamera cam, PlaceFrame place, MarchConstants k, float px, float py, float xi, Rule rule,
            Counts c, out float lum)
        {
            lum = 0f;
            Double3 o = cam.Position, d = cam.Ray(px + 0.5, py + 0.5);
            c.Rays++;
            double rTop = k.ShellR[0], rBot = k.ShellR[1], rG = k.ShellR[2];
            double a0, a1, g0, g1;
            bool hitTop = Sphere(o, d, rTop, out a0, out a1);
            // S0 P17 (P17-CHECK C1): the segment through lifted tiles (twin CloudDensityField.cginc FieldShellLift)
            if (!ShellLift(f, place, o, d, rTop, hitTop, ref a0, ref a1, k)) return 0f;
            bool below = Sphere(o, d, rBot, out g0, out g1);
            // the occupied region's sphere and the ground (the merged distance of the S0 poses over the sea)
            Double3 bc = new Double3(k.Bounds[0], k.Bounds[1], k.Bounds[2]);
            double bb = Double3.Dot(bc, d), bd = (double)k.Bounds[3] * k.Bounds[3] - (Double3.Dot(bc, bc) - bb * bb);
            if (bd < 0.0) return 0f;
            double ga, gb, ground = Sphere(o, d, rG, out ga, out gb) && gb > 0.0 ? (ga > 0.0 ? ga : gb) : double.MaxValue;
            double lo = Math.Max(bb - Math.Sqrt(bd), 0.0), hi = Math.Min(bb + Math.Sqrt(bd), ground);
            var st = new State { S = CoverageMarchState.Start(), LStar = Far, LightT = -Far };
            double sA = Math.Max(Math.Max(a0, 0.0), lo), sB = Math.Min(below ? g0 : a1, hi);
            if (below && g1 < 0.0) sB = Math.Min(a1, hi);
            if (below && g0 < 0.0 && g1 >= 0.0) sB = sA;
            c.MarchedRays++;
            if (sB > sA) Segment(f, place, k, o, d, (float)sA, (float)sB, xi, rule, ref st, c);
            if (below && g1 >= 0.0 && CoverageMarch.ExpectedTransmittance(st.S) >= k.Limits[1])
            {
                double s2A = Math.Max(Math.Max(g1, 0.0), lo), s2B = Math.Min(a1, hi);
                if (s2B > s2A) Segment(f, place, k, o, d, (float)s2A, (float)s2B, xi, rule, ref st, c);
            }
            float alpha = 1f - CoverageMarch.ExpectedTransmittance(st.S);
            c.Samples += st.N;
            c.Alpha += alpha;
            lum = st.S.L.R;
            return alpha;
        }

        private struct State
        {
            internal CoverageMarchState S;
            internal float M, Quiet, LStar, TLast, HLast, LightT, LightJ, LightW;
            internal int N;
            internal bool CloudBefore;
        }

        // THE MARCH SEGMENT OVER LIFTED GROUND (S0 P17, P17-CHECK C1; GPU twin CloudDensityField.cginc FieldShellLift, the same walk in
        // double): without a vertical map or a lift the flat shell's roots a0 / a1 unchanged; else the first entry from the extended top
        // sphere (flat top + the largest lift) forward to the flat entry and the last exit backward from the extended exit to the flat exit,
        // in stretches, each against the top sphere raised by the lift max chain's block at the stretch start (ChainShellLift); the walk's
        // cap takes the extended roots. Returns whether the ray has a segment.
        internal const int LiftWalk = 32;

        internal static bool ShellLift(DensityFieldSlice f, PlaceFrame place, Double3 o, Double3 d, double rTop, bool hitTop, ref double a0, ref double a1,
            MarchConstants k = null)
        {
            Chain.FieldChainRead w = f.Weather;
            // GPF-1: the lift comes only from the lift max chain (the map's lift tiles are gone); without it the flat shell
            if (f.Vertical != null && w != null && w.Ground != null) return ChainShellLift(f, w, place, o, d, rTop, hitTop, ref a0, ref a1, k);
            return hitTop;
        }

        // GPF-1 item 4 THE WALK ON THE LIFT MAX CHAIN (twin CloudDensityField.cginc FieldShellLift / FieldLiftLevel / FieldLiftBlock): the same
        // walk, each stretch the block's margin (m at R: a ray metre moves the point by at most a metre at R), the block at the walk's level
        internal static bool ChainShellLift(DensityFieldSlice f, Chain.FieldChainRead w, PlaceFrame place, Double3 o, Double3 d, double rTop, bool hitTop,
            ref double a0, ref double a1, MarchConstants k)
        {
            Chain.FieldTerrainChain g = w.Ground;
            float lm = g.LiftMaxM;
            if (!(lm > 0f)) return hitTop;
            double x0, x1;
            if (!Sphere(o, d, rTop + lm, out x0, out x1) || x1 < 0.0) return hitTop;
            bool flatOk = hitTop && a1 >= 0.0;
            double stop = flatOk ? Math.Max(a0, 0.0) : x1, t = Math.Max(x0, 0.0), ent = stop;
            bool done = false, any = flatOk;
            float lamFar = LamAt(w, place, k, o, d, stop);
            for (int i = 0; i < LiftWalk; i++)
            {
                if (!(t < stop))
                {
                    done = true;
                    break;
                }
                double px, py, pz, s0, s1;
                place.Chart(o + d * t, out px, out py, out pz);
                float mg;
                double l = g.LiftBlock(w, (float)px, (float)py, LiftLevel(w, (float)(stop - t), LiftWalk - i, lamFar), out mg);
                double tn = Math.Min(t + mg, stop);
                if (l > 0.0 && Sphere(o, d, rTop + l, out s0, out s1) && s1 >= t && s0 <= tn)
                {
                    ent = Math.Max(s0, t);
                    any = true;
                    done = true;
                    break;
                }
                t = tn;
            }
            if (!done)
            {
                ent = Math.Max(x0, 0.0);
                any = true;
            }
            if (!any) return false;
            double e0 = flatOk && ent >= stop ? a0 : ent;
            double stopB = flatOk ? a1 : e0, ext = stopB;
            t = x1;
            done = false;
            lamFar = LamAt(w, place, k, o, d, x1);
            for (int j = 0; j < LiftWalk; j++)
            {
                if (!(t > stopB))
                {
                    done = true;
                    break;
                }
                double px, py, pz, s0, s1;
                place.Chart(o + d * t, out px, out py, out pz);
                float mg;
                double l = g.LiftBlock(w, (float)px, (float)py, LiftLevel(w, (float)(t - stopB), LiftWalk - j, lamFar), out mg);
                double tp = Math.Max(t - mg, stopB);
                if (l > 0.0 && Sphere(o, d, rTop + l, out s0, out s1) && s1 >= tp && s0 <= t)
                {
                    ext = Math.Min(s1, t);
                    done = true;
                    break;
                }
                t = tp;
            }
            if (!done) ext = x1;
            a1 = flatOk && ext <= stopB ? a1 : ext;
            a0 = e0;
            return true;
        }

        // lambda at the march footprint of ray distance t (0 without march constants)
        private static float LamAt(Chain.FieldChainRead w, PlaceFrame place, MarchConstants k, Double3 o, Double3 d, double t)
        {
            return k == null ? 0f : w.Lambda(Footprint(k, (float)t));
        }

        // twin FieldLiftLevel
        internal static int LiftLevel(Chain.FieldChainRead w, float remM, int left, float lamFar)
        {
            float need = remM / (Math.Max(left, 1) * 0.5f * (w.TexelLowM * Chain.FieldTerrainChain.WalkMetric));
            int l = need > 1f ? (int)Math.Ceiling(Math.Log(need, 2.0)) : 0;
            return Math.Max(0, Math.Min(Math.Max(l, (int)Math.Ceiling(lamFar)), w.Levels - 1));
        }

        private static bool Sphere(Double3 o, Double3 d, double r, out double t0, out double t1)
        {
            double b = Double3.Dot(o, d), c = Double3.Dot(o, o) - r * r, disc = b * b - c;
            t0 = t1 = 0.0;
            if (disc < 0.0) return false;
            double s = Math.Sqrt(disc);
            t0 = -b - s;
            t1 = -b + s;
            return true;
        }

        private static CoverageSample Query(DensityFieldSlice f, PlaceFrame place, MarchConstants k, Double3 o, Double3 d, float ts, float dl,
            out float clear, out float h, out float cosZ, Rule rule)
        {
            float qx, qy;
            return Query(f, place, k, o, d, ts, dl, out clear, out h, out cosZ, rule, out qx, out qy);
        }

        private static CoverageSample Query(DensityFieldSlice f, PlaceFrame place, MarchConstants k, Double3 o, Double3 d, float ts, float dl,
            out float clear, out float h, out float cosZ, Rule rule, out float qx, out float qy, float rayT = 1f)
        {
            Double3 p = o + d * ts;
            double x, y, z;
            place.Chart(p, out x, out y, out z);
            h = (float)z;
            qx = (float)x;
            qy = (float)y;
            cosZ = (float)(Double3.Dot(d, p) / p.Length);
            float vx = (float)Double3.Dot(d, place.East), vy = (float)Double3.Dot(d, place.North), vz = (float)Double3.Dot(d, place.Up);
            float w = Footprint(k, ts);
            // FS18 (3) the ray's transmittance for the billow T cut during this query only (the light taps after it read at 1)
            CoverageSample s;
            f.RayT = rayT;
            try
            {
                s = f.Sample((float)x, (float)y, h, w, dl, vx, vy, vz, 0f, out clear);
            }
            finally
            {
                f.RayT = 1f;
            }
            if (!rule.Ceiling && !(s.CVol > 0f)) clear = SlabClear(f, (float)x, (float)y, h, Math.Max(Math.Max(w, 0.25f * dl), 1e-6f), dl, vx, vy, vz);
            s.Omega0 = k.Light[3];
            s.LPar = Math.Max(s.LPar, 1e-3f);
            return s;
        }

        // The FS6 clear distance (type slabs [BaseM - 2.5 BaseLumpM - bv / 2, TopM + bv / 2], the cell edge, the cap): the "before" of the
        // dome ceiling.
        private static float SlabClear(DensityFieldSlice f, float x, float y, float z, float w, float dl, float vx, float vy, float vz)
        {
            float cuMax, scMax, edge;
            f.Map.CellBound(x, y, out cuMax, out scMax, out edge);
            float clear = float.PositiveInfinity;
            bool any = false;
            for (int ti = 0; ti < f.Types.Length; ti++)
            {
                FieldType t = f.Types[ti];
                if (!((ti == 0 ? cuMax : scMax) > 0f)) continue;
                any = true;
                float bv = Math.Max(t.BandM, f.VStepFactor * dl * Math.Abs(vz));
                float lo = t.BaseM - DensityFieldSlice.LumpClamp * t.BaseLumpM - 0.5f * bv, hi = t.TopM + 0.5f * bv;
                clear = Math.Min(clear, Math.Max(z < lo ? lo - z : (z > hi ? z - hi : 0f), 0f));
            }
            float r = any ? Math.Min(clear, edge) : edge / Math.Max((float)Math.Sqrt(vx * vx + vy * vy), 1e-3f);
            return r >= 0f && r < float.PositiveInfinity ? Math.Min(r, DensityFieldSlice.ClearMaxM) : 0f;
        }

        // MarchFootprint (CloudMarchCore.cginc).
        internal static float Footprint(MarchConstants k, float t)
        {
            float a = k.Footprint[2] * k.Footprint[0], b = k.Footprint[1];
            return (a + k.Footprint[3] * (b - a)) * Math.Max(t, 0f);
        }

        private static void Segment(DensityFieldSlice f, PlaceFrame place, MarchConstants k, Double3 o, Double3 d, float tA, float tB, float xi,
            Rule rule, ref State st, Counts c)
        {
            float alphaMax = k.Step[0], cStep = k.Step[1], hCell = k.Step[2], minStep = k.Step[3];
            float nMax = Math.Min(k.Limits[0], 4096f), tMin = k.Limits[1];
            int reqMax = Math.Min((int)k.Limits[2], 8);
            float clearFloor = k.Floor2[0];
            float t = tA, pred = Far;
            bool afterClear = true;
            while (t < tB && st.N < nMax)
            {
                Double3 pc = o + d * t;
                float cosZ0 = (float)(Double3.Dot(d, pc) / pc.Length);
                float w = Footprint(k, t);
                float geo = Math.Min(cStep * w, hCell / Math.Max(Math.Abs(cosZ0), 1e-3f));
                float dl0 = Math.Min(Math.Min(geo, pred), tB - t);
                float fl = Math.Min(StepAllocator.Floor(w, st.M, minStep, hCell, cosZ0), tB - t);
                if (afterClear) fl = Math.Min(Math.Max(fl, clearFloor), tB - t);
                float dl = Math.Max(dl0, fl);
                if (fl > dl0) c.FloorSteps++;
                float ts = t + xi * dl;
                float clear, h, cosZ, qx, qy;
                float rayT = CoverageMarch.ExpectedTransmittance(st.S);
                CoverageSample x = Query(f, place, k, o, d, ts, dl, out clear, out h, out cosZ, rule, out qx, out qy, rayT);
                st.N++;
                bool any = x.CVol > 0f;
                float clearHere = any ? 0f : clear;
                if (!any && rule.OracleStepM > 0f) clearHere = Math.Max(clearHere, Oracle(f, place, k, o, d, ts, clearFloor, rule.OracleStepM));
                if (!any && rule.CheckEmptySkips && clearHere > 0f) CheckEmptySkip(f, place, o, d, ts, clearHere, qx, qy, rule.CheckStepM, c);
                if (!any && rule.CheckSkipStepM > 0f && clearHere > 0f) CheckSkip(f, place, k, o, d, ts, clearHere, clearFloor, rule.CheckSkipStepM, c);
                if (any)
                {
                    for (int q = 0; q < reqMax; q++)
                    {
                        float lo = Math.Min(StepAllocator.Floor(w, st.M, minStep, hCell, cosZ0), dl);
                        float bound = Math.Max(StepAllocator.OpacityBoundClosed(x, lo, dl, alphaMax), lo);
                        if (bound >= 0.999f * dl || st.N >= nMax) break;
                        if (StepAllocator.KeepStep(x, dl, alphaMax, rule.RequeryKappa)) break;
                        dl = bound;
                        ts = t + xi * dl;
                        x = Query(f, place, k, o, d, ts, dl, out clear, out h, out cosZ, rule, out qx, out qy, rayT);
                        st.N++;
                        c.Requeries++;
                        if (afterClear) c.RequeriesAfterClear++;
                        any = x.CVol > 0f;
                        if (!any) break;
                    }
                }
                c.Steps++;
                if (afterClear) c.StepsAfterClear++;
                float lv = f.LastUnionLvM > 0f ? f.LastUnionLvM : k.Overlap[0], bodyW = f.LastBodyWidthM;
                Apply(ref st, x, any, ts, h, dl, lv, bodyW, k, any ? J(ref st, rule, k, place, d, qx, qy, h, ts, x, dl) : 0f, rule);
                if (rule.Log != null) rule.Log.Add(new[] { ts, dl, x.CVol });
                if (ts + clearHere > t + dl) c.SkipSteps++;
                t = Math.Max(t + dl, ts + clearHere);
                float wn = Footprint(k, t);
                float flNext = StepAllocator.Floor(wn, st.M, minStep, hCell, cosZ0);
                afterClear = !any;
                if (any) pred = Math.Max(StepAllocator.OpacityBoundClosed(x, Math.Min(flNext, geo), geo, alphaMax), flNext);
                else pred = Far;
                if (!(CoverageMarch.ExpectedTransmittance(st.S) >= tMin)) return;
            }
            if (t < tB && CoverageMarch.ExpectedTransmittance(st.S) >= tMin)
            {
                c.CapHits++;
                int ks = Math.Max(1, Math.Min((int)k.Floor2[1], 16));
                float dl = (tB - t) / ks;
                for (int kc = 0; kc < ks; kc++)
                {
                    float ts = t + xi * dl;
                    float clear, h, cosZ, qx, qy;
                    CoverageSample x = Query(f, place, k, o, d, ts, dl, out clear, out h, out cosZ, rule, out qx, out qy,
                        CoverageMarch.ExpectedTransmittance(st.S));
                    st.N++;
                    c.CapSteps++;
                    bool any = x.CVol > 0f;
                    float lv = f.LastUnionLvM > 0f ? f.LastUnionLvM : k.Overlap[0], bodyW = f.LastBodyWidthM;
                    Apply(ref st, x, any, ts, h, dl, lv, bodyW, k, any ? J(ref st, rule, k, place, d, qx, qy, h, ts, x, dl) : 0f, rule);
                    t += dl;
                    if (!(CoverageMarch.ExpectedTransmittance(st.S) >= tMin)) break;
                }
            }
        }

        // FS11 (d) Rule.CheckEmptySkips: a skip from an empty cell stays in that cell along the true chart path.
        private static void CheckEmptySkip(DensityFieldSlice f, PlaceFrame place, Double3 o, Double3 d, float ts, float skip, float qx, float qy, float stepM,
            Counts c)
        {
            float cuMin, cuMax, scMin, scMax, edge;
            f.Map.CellBound(qx, qy, out cuMin, out cuMax, out scMin, out scMax, out edge);
            if (!f.MeasureEmpty && Math.Max(cuMax, scMax) > 0f) return;
            c.EmptySkips++;
            int i0, j0;
            f.Map.CellIndex(qx, qy, out i0, out j0);
            for (float s = stepM; s < skip; s += stepM)
            {
                double x, y, z;
                place.Chart(o + d * (ts + s), out x, out y, out z);
                int i, j;
                f.Map.CellIndex((float)x, (float)y, out i, out j);
                if (i != i0 || j != j0)
                {
                    c.EmptySkipViolations++;
                    return;
                }
            }
        }

        // FS17 (3) Rule.CheckSkipStepM: every point of a skipped span (each at its own footprint, a step of the clear-air floor) must be clear
        // (Counts.SkipChecks / SkipViolations).
        private static void CheckSkip(DensityFieldSlice f, PlaceFrame place, MarchConstants k, Double3 o, Double3 d, float ts, float skip, float floorM,
            float stepM, Counts c)
        {
            float vx = (float)Double3.Dot(d, place.East), vy = (float)Double3.Dot(d, place.North), vz = (float)Double3.Dot(d, place.Up);
            c.SkipChecks++;
            for (float s = stepM; s < skip; s += stepM)
            {
                double x, y, z;
                place.Chart(o + d * (ts + s), out x, out y, out z);
                float clr;
                if (f.Sample((float)x, (float)y, (float)z, Footprint(k, ts + s), floorM, vx, vy, vz, 0f, out clr).CVol > 0f)
                {
                    c.SkipViolations++;
                    return;
                }
            }
        }

        // FS11 (D) the perfect skip from the clear sample at ts (Rule.OracleStepM).
        private static float Oracle(DensityFieldSlice f, PlaceFrame place, MarchConstants k, Double3 o, Double3 d, float ts, float floorM, float stepM)
        {
            float vx = (float)Double3.Dot(d, place.East), vy = (float)Double3.Dot(d, place.North), vz = (float)Double3.Dot(d, place.Up);
            for (float s = stepM; s <= DensityFieldSlice.ClearMaxM; s += stepM)
            {
                Double3 p = o + d * (ts + s);
                double x, y, z;
                place.Chart(p, out x, out y, out z);
                float clr;
                if (f.Sample((float)x, (float)y, (float)z, Footprint(k, ts + s), floorM, vx, vy, vz, 0f, out clr).CVol > 0f)
                    return Math.Max(s - stepM, 0f);
            }
            return DensityFieldSlice.ClearMaxM;
        }

        // The J of a cloudy sample: the flat J, or rule.LightJ at the sample (reused within max(ReuseM, 2 w_F) of the last computed one along
        // the ray, CloudFieldLight.cginc FieldLightPrepare).
        // FS18 (1): or reused by the sample's weight in the pixel, w = T_before x the step's opacity (FieldCost.ReuseByWeight; GPU
        // FieldLightPrepare with MARCH_LIGHT_WEIGHT); the summed weight since the last computed J in st.LightW.
        private static float J(ref State st, Rule rule, MarchConstants k, PlaceFrame place, Double3 d, float x, float y, float z, float ts,
            CoverageSample s, float dl)
        {
            if (rule.LightJ == null) return k.Light[0];
            float wF = Footprint(k, ts);
            if (Math.Abs(ts - st.LightT) <= Math.Max(rule.ReuseM, rule.ReuseFoot * wF)) return st.LightJ;
            if (rule.WeightReuse)
            {
                float w = CoverageMarch.ExpectedTransmittance(st.S) * StepAllocator.Opacity(s, dl);
                if (FieldCost.ReuseByWeight(st.LightT > -0.5f * Far, w, st.LightW))
                {
                    st.LightW += w;
                    return st.LightJ;
                }
            }
            float vx = (float)Double3.Dot(d, place.East), vy = (float)Double3.Dot(d, place.North), vz = (float)Double3.Dot(d, place.Up);
            st.LightJ = rule.LightJ(x, y, z, wF, vx, vy, vz);
            st.LightT = ts;
            st.LightW = 0f;
            return st.LightJ;
        }

        // GF-V8 THE HORIZONTAL OVERLAP LENGTH of two cloudy samples of one ray (twin CloudMarchLoop.cginc MarchApply): a far sample stands
        // for the field over its footprint box (side w); the next sample's box is shifted by dx_perp, and the two boxes hold the same
        // sub-footprint clouds until the shift is a footprint, so they decorrelate over max(L_par, w) (w << L_par: the pencil ray's chord,
        // the near views unchanged; w >> L_par: the box). With L_par alone a slant ray at an orbit footprint (w ~5 km, shift ~25 m per step,
        // L_par the far slab's chord, tens of m) made every step a new random draw. CPU twin, uniform Cu .415 (GfV8OpacityExplore): V8 inner
        // ring .547 -> .401 against the fine march's .428 along the same rays; 300 km nadir .592 -> .420 (fine .425); 100 km pitch 60 .561 ->
        // .484 (fine .467); 20 km pitch 45 .569 -> .559 (fine .570); 3 km and 1.5 km unchanged within .001. (L_par + w: 20 km .549.)
        // GF-V8b: the box's shared content is bounded by the bodies' width as well: the box's pencils move along themselves by the step, so
        // a pencil leaves its body after a horizontal shift of a body width W = 2 r_C (DensityFieldSlice.LastBodyWidthM, GPU g_fsLh) however
        // wide the box; the shift decorrelates over the smaller of box and body, max(L_par, min(w, W)). With w alone the V8 ring's slant
        // steps stayed fully correlated while their footprint discs (vertical spread ~ w h_z) each held a thin part of the layer (the ring's
        // outer third: largest c_vol .22 against the nadir pixel's .32): the ring realised .401 under the nadir pixel's .427 and the fine
        // march's .416-.428. GfV8OpacityExplore (Cu .415, the same rays; max(L_par, w) / this / fine): V8 ring .401 / .419 / .416 (with the
        // deck .014: .404 / .422 / .427); 300 km nadir .428 / .441 / .433; 100 km pitch 60 .482 / .485 / .463; 20 km, 3 km, 1.5 km
        // unchanged (w <= W there).
        internal static float HorizontalOverlapM(float lPar, float w, float bodyW)
        {
            return Math.Max(lPar, Math.Min(w, bodyW));
        }

        // MarchApply + MarchQuietUpdate with the sample's J (J above).
        private static void Apply(ref State st, CoverageSample x, bool any, float ts, float h, float dl, float lv, float bodyW, MarchConstants k, float j,
            Rule rule)
        {
            float wOverlap = rule.FootprintOverlap ? Footprint(k, ts) : 0f;
            float mBefore = st.M;
            if (any)
            {
                float alpha = 1f;
                if (st.CloudBefore)
                {
                    float dt = ts - st.TLast, dz = h - st.HLast;
                    float lh = rule.Horizontal != null ? rule.Horizontal(x, Footprint(k, ts), bodyW) : HorizontalOverlapM(x.LPar, wOverlap, bodyW);
                    alpha = CoverageMarch.OverlapAlpha(dz, lv, (float)Math.Sqrt(Math.Max(dt * dt - dz * dz, 0f)), lh);
                }
                CoverageStepResult r = CoverageMarch.Step(ref st.S, x, dl, alpha, MarchRgb.Grey(j), ContinuousMedia.None);
                st.M += r.Ci * r.D;
                if (x.K > 0f) st.LStar = 1f / ((1f - MarchG) * x.K);
                st.TLast = ts;
                st.HLast = h;
                st.CloudBefore = true;
            }
            if (st.M - mBefore < ExitMd)
            {
                st.Quiet += dl;
                if (st.Quiet >= 0.5f * st.LStar)
                {
                    st.M = 0f;
                    st.Quiet = 0f;
                }
            }
            else st.Quiet = 0f;
        }
    }
}
