using System;
using ReDefinition.Atmospheres.Skeleton;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE FLOAT TWIN OF THE GPU TRAJECTORY (P19 round 2, P19-CHECK 1b step 4): ReDefinitionAtmospheresRdf.compute's RdfTraceLevel event loop
    // in C# float, over the packed slots (PackedSkeleton), so the CPU predicts the GPU's parity against the double twin (RdfTrace), not half
    // of it. Same phases, same quantised substep decisions, same stage selection as the kernel; the surface (water, h_eff) is read through
    // the body's sampler rounded to float (the kernel has its own float cube read).
    internal sealed class RdfTraceFloat
    {
        private readonly float[] slots, b;
        private readonly SkeletonBody body;
        private readonly float[] steps; // per step: dt, start, mid, end offsets
        private readonly int n;
        private readonly int keyMod;
        private readonly float window;

        internal RdfTraceFloat(SkeletonBody skeletonBody, float[] packedSlots, float[] bodyConstants, RdfSchedule sch, long keyLattice)
        {
            body = skeletonBody;
            slots = packedSlots;
            b = bodyConstants;
            n = sch.Steps;
            steps = new float[4 * n];
            for (int j = 0; j < n; j++)
            {
                steps[4 * j] = (float)sch.Dt[j];
                steps[4 * j + 1] = sch.StartOffset[j];
                steps[4 * j + 2] = sch.MidOffset[j];
                steps[4 * j + 3] = sch.EndOffset[j];
            }
            keyMod = RdfPackLayout.SlotOf(keyLattice);
            window = (float)sch.Window;
        }

        private float Water(float la, float lo) { return (float)body.WaterAt(la, lo); }
        private float HEff(float la, float lo) { return (float)body.HEffAt(la, lo); }

        // the saturation mixing ratio in the body's column (D-MOD-1 G2; RdfTraceCommon.cginc RdfQs), on the one mixed-phase reference
        private float Qs(float lat, float zE) { return RdfReference.SaturationQF(body.RequiredWeather, lat, zE); }

        internal static float Qs(BodyParameters.BodyWeather w, float lat, float zE) { return RdfReference.SaturationQF(w, lat, zE); }

        // the body column's pressure (hPa) at zE (HLSL RdfPressure)
        internal static float Pressure(BodyParameters.BodyWeather w, float lat, float zE) { return Fm.Exp(w.Column.LnPressureF(lat, zE)); }

        // THE START VALUE'S RH (RdfReference.ClimateRh in float; HLSL RdfClimateRh): wBody the level's skeleton w (body m/s)
        internal static float StartRh(BodyParameters.BodyWeather bw, float lat, float zE, float water, float wBody, float sv, float st)
        {
            return Fm.Clamp(ClimateTable.StartRhF(lat, Pressure(bw, lat, zE), water) + (float)RdfReference.RhClimW * Fm.Tanh(wBody * sv / st / (float)RdfReference.RhClimW0E),
                (float)RdfReference.RhClimMin, (float)RdfReference.RhClimMax);
        }

        // THE BOUNDARY LAYER'S TABLE TARGET q (RdfReference.SurfaceQ in float; HLSL RdfSurfaceQ)
        internal static float SurfaceQ(BodyParameters.BodyWeather bw, float lat, float hE, float water)
        {
            return ClimateTable.SurfaceRhF(lat, water) * Qs(bw, lat, Math.Max(hE, 0f));
        }

        // the level-0 parcel's height over a ground at hE: BlArrivalShare x z_i (RdfReference.ArrivalHeightE m = 0; HLSL RdfArrivalZ)
        internal static float ArrivalZ0(float hE, float zi)
        {
            return Math.Min(Math.Max(hE, 0f) + (float)RdfReference.BlArrivalShare * zi, (float)RdfReference.TropopauseE);
        }

        // THE BL BUDGET'S RATE AND TARGET (RdfReference.BlSource in float; HLSL RdfBlSource)
        internal static void BlSource(BodyParameters.BodyWeather bw, float lat, float hE, float water, float zi, float uE, out float k, out float qStar)
        {
            float w = Fm.Clamp(water, 0f, 1f);
            float zTop = Math.Max(hE, 0f) + zi;
            float pTop = Pressure(bw, lat, zTop);
            float qFt = ClimateTable.StartRhF(lat, pTop, w) * Qs(bw, lat, zTop);
            float ce = (float)RdfReference.BulkCe * uE;
            float qs0 = Qs(bw, lat, 0f);
            float zUp = zTop + (float)RdfReference.StratDzE;
            float e = Entrainment(bw, ce, qs0, ClimateTable.SurfaceRhF(lat, 1f), zi, bw.Column.TemperatureKF(lat, zTop), pTop,
                bw.Column.TemperatureKF(lat, zUp), Pressure(bw, lat, zUp));
            float kO = (ce + e) / zi;
            float fO = (ce * (float)RdfReference.SeaQsFactor * qs0 + e * qFt) / zi;
            float kL = 1f / (float)RdfReference.EvapTauE;
            float fL = kL * SurfaceQ(bw, lat, hE, 0f);
            k = w * kO + (1f - w) * kL;
            qStar = k > 0f ? (w * fO + (1f - w) * fL) / k : 0f;
        }

        // THE FLUX-SCALED ENTRAINMENT VELOCITY (RdfReference.Entrainment in float; HLSL RdfEntrainment)
        internal static float Entrainment(BodyParameters.BodyWeather bw, float ce, float qs0, float rhOcean, float zi, float t1, float p1, float t2,
            float p2)
        {
            float g = (float)bw.Composition.G;
            float n2 = g / (float)RdfReference.StratDzE * (t2 / t1 * Fm.Pow(p1 / p2, (float)bw.Composition.Kappa) - 1f);
            n2 = Math.Max(n2, (float)RdfReference.N2MinE);
            float dq = Math.Max(((float)RdfReference.SeaQsFactor - rhOcean) * qs0, 0f);
            float b0 = g * (1f / (float)bw.Condensable.Epsilon - 1f) * ce * dq;
            return (1f + 2f * (float)RdfReference.EntrainmentA) * b0 / (n2 * zi);
        }

        private struct V
        {
            internal float X, Y, Z;
            internal V(float x, float y, float z) { X = x; Y = y; Z = z; }
            public static V operator +(V a, V c) { return new V(a.X + c.X, a.Y + c.Y, a.Z + c.Z); }
            public static V operator -(V a, V c) { return new V(a.X - c.X, a.Y - c.Y, a.Z - c.Z); }
            public static V operator *(V a, float s) { return new V(a.X * s, a.Y * s, a.Z * s); }
            internal float Dot(V c) { return X * c.X + Y * c.Y + Z * c.Z; }
            internal V Cross(V c) { return new V(Y * c.Z - Z * c.Y, Z * c.X - X * c.Z, X * c.Y - Y * c.X); }
            internal float Length { get { return Fm.Sqrt(X * X + Y * Y + Z * Z); } }
            internal V Normalized { get { float l = Length; return new V(X / l, Y / l, Z / l); } }
        }

        private static V Tangent(V p, float e, float nn)
        {
            float r = Fm.Sqrt(p.X * p.X + p.Y * p.Y);
            V E = r > 1e-12f ? new V(-p.Y / r, p.X / r, 0f) : new V(0f, 1f, 0f);
            V N = p.Cross(E);
            return E * e + N * nn;
        }

        private static V Move(V p, V v, float dt, float R)
        {
            V t = v - p * p.Dot(v);
            float sp = t.Length;
            if (sp == 0f || dt == 0f) return p;
            float a = sp * dt / R;
            return (p * Fm.Cos(a) + t * (1f / sp) * Fm.Sin(a)).Normalized;
        }

        private static V Carry(V a, V c, V v)
        {
            V k = a.Cross(c);
            float s = k.Length;
            if (s == 0f) return v;
            k = k * (1f / s);
            float ang = Fm.Atan2(s, a.Dot(c));
            float co = Fm.Cos(ang), sn = Fm.Sin(ang);
            return v * co + k.Cross(v) * sn + k * (k.Dot(v) * (1f - co));
        }

        private static void LatLon(V p, out float lat, out float lon)
        {
            lat = Fm.Atan2(p.Z, Fm.Sqrt(p.X * p.X + p.Y * p.Y));
            lon = Fm.Atan2(p.Y, p.X);
        }

        private static float Quantise(float x) { return Fm.Floor(x * (float)RdfReference.StepQuantum + 0.5f) / (float)RdfReference.StepQuantum; }

        private static int Count(float x) { return (int)Fm.Clamp((float)Math.Ceiling(Quantise(x)), 1f, RdfReference.MaxSubsteps); }

        // RdfStage of the kernel: the step's lattice stages, both bracketing ones interpolated between them
        private void Stage(int j, float rel, V p, int m, out float we, out float wn, out float w, out float zeta)
        {
            float lat, lon;
            LatLon(p, out lat, out lon);
            float dt = steps[4 * j], u = rel / dt * 2f, t = 0f;
            int a, c;
            if (u <= 0f) { a = c = 0; }
            else if (u >= 2f) { a = c = 2; }
            else
            {
                a = u < 1f ? 0 : 1;
                t = u - a;
                c = t > 0f ? a + 1 : a;
            }
            we = wn = w = zeta = 0f;
            int count = c != a ? 2 : 1;
            for (int q = 0; q < count; q++)
            {
                int s = q == 0 ? a : c;
                float slotRel = 0.5f * s * dt;
                int off = (int)steps[4 * j + 1 + s];
                int slot = ((keyMod - off) % RdfPackLayout.SlotCount + RdfPackLayout.SlotCount) % RdfPackLayout.SlotCount;
                float e1, n1, w1, z1;
                PackedSkeleton.Eval(slots, slot * RdfPackLayout.SlotFloats, b, body.Ref, p.X, p.Y, p.Z, lat, lon, m, slotRel - rel, Water, HEff, out e1, out n1,
                    out w1, out z1);
                if (q == 0) { we = e1; wn = n1; w = w1; zeta = z1; }
                else
                {
                    we += (e1 - we) * t;
                    wn += (n1 - wn) * t;
                    w += (w1 - w) * t;
                    zeta += (z1 - zeta) * t;
                }
            }
        }

        // one level's back trajectory; returns RH, the origin (lat, lon) and the substep and doubling counts
        internal float Trace(float latA, float lonA, int m, out float oLat, out float oLon, out int extra, System.Collections.Generic.List<double[]> log = null)
        {
            float R = b[0], Sv = b[2], St = b[3], tau = b[27];
            // grid L0's texel, as the HLSL (RDF_CUBE_N); D-GF-33: was a literal 256f
            float texelM = 0.5f * Fm.Pi * R / ReDefinition.Atmospheres.BodyParameters.L0Cube.N;
            var p = new V(Fm.Cos(latA) * Fm.Cos(lonA), Fm.Cos(latA) * Fm.Sin(lonA), Fm.Sin(latA));
            float lat = latA, lon = lonA;
            float h0 = Math.Max(HEff(lat, lon) * Sv, 0f);
            float z = m == 0 ? h0 + (float)RdfReference.BlArrivalShare * ClimateTable.ZiF(lat, Water(lat, lon)) : Math.Max(m == 1 ? 5000f : 9000f, h0 + (float)RdfReference.LevelGroundClearE);
            z = Math.Min(z, (float)RdfReference.TropopauseE);
            float qsArr = Qs(lat, z);
            float cC = 1f, cA = 1f, cB = 0f;
            int j = 0, phase = 0, ns = 1, i = 0;
            extra = 0;
            float h = steps[0], zeta = 0f, q = 0f, tol = 0f, tolZ = 0f;
            float w1e = 0f, w1n = 0f, w1w = 0f, w2Fe = 0f, w2Fn = 0f, w2Fw = 0f, wq1 = 0f;
            V k1v = p, k2v = p, pmFull = p, pm = p, pFull = p, pq = p, p1 = p, pq2 = p;
            for (int guard = 0; guard < 16384; guard++)
            {
                float dt = steps[4 * j];
                V pe = phase == 1 ? pmFull : (phase == 3 ? pm : (phase == 5 ? pq : (phase == 6 ? p1 : (phase == 7 ? pq2 : p))));
                float rel = phase == 0 ? 0f : (phase == 1 ? 0.5f * dt : (phase == 2 ? i * h : (phase == 3 ? i * h + 0.5f * h
                    : (phase == 5 ? 0.25f * dt : (phase == 6 ? 0.5f * dt : (phase == 7 ? 0.75f * dt : dt))))));
                float we, wn, wv, zv;
                Stage(j, rel, pe, m, out we, out wn, out wv, out zv);
                if (phase == 4)
                {
                    float rr = StartRh(body.RequiredWeather, lat, z, Water(lat, lon), wv, Sv, St);
                    q = Math.Min(cC, cA * rr * Qs(lat, z) + cB);
                    break;
                }
                bool apply = false, decide = false;
                float awe = we, awn = wn, aw = wv;
                if (phase == 0)
                {
                    w1e = we;
                    w1n = wn;
                    w1w = wv;
                    zeta = zv;
                    k1v = Tangent(p, we, wn);
                    pmFull = Move(p, k1v, -0.5f * dt, R);
                    phase = 1;
                }
                else if (phase == 1)
                {
                    w2Fe = we;
                    w2Fn = wn;
                    w2Fw = wv;
                    k2v = Carry(pmFull, p, Tangent(pmFull, we, wn));
                    float dk = (k2v - k1v).Length;
                    tol = (float)RdfReference.StepTolTexel * texelM * dt / window;
                    tolZ = (float)RdfReference.StepTolZE * dt / window;
                    float dzGate = Math.Abs(wv - w1w) * Sv * dt;
                    ns = Count(dt * Math.Max(zeta, zv) / ((float)RdfReference.VortexStepShare * 4f * Fm.Pi));
                    if (Quantise(dk * dt / ((float)RdfReference.StepGate * tol)) > 1f || Quantise(dzGate / ((float)RdfReference.StepGate * tolZ)) > 1f)
                    {
                        pFull = Move(p, k2v, -dt, R);
                        pq = Move(p, k1v, -0.25f * dt, R);
                        phase = 5;
                    }
                    else decide = true;
                }
                else if (phase == 5)
                {
                    wq1 = wv;
                    p1 = Move(p, Carry(pq, p, Tangent(pq, we, wn)), -0.5f * dt, R);
                    phase = 6;
                }
                else if (phase == 6)
                {
                    pq2 = Move(p1, Tangent(p1, we, wn), -0.25f * dt, R);
                    phase = 7;
                }
                else if (phase == 7)
                {
                    V p2 = Move(p1, Carry(pq2, p1, Tangent(pq2, we, wn)), -0.5f * dt, R);
                    float e = Fm.Atan2(pFull.Cross(p2).Length, pFull.Dot(p2)) * R;
                    ns = Math.Max(ns, Count(Fm.Sqrt(4f * e / (3f * tol))));
                    float ez = Math.Abs(w2Fw - 0.5f * (wq1 + wv)) * Sv * dt;
                    ns = Math.Max(ns, Count(Fm.Sqrt(4f * ez / (3f * tolZ))));
                    decide = true;
                }
                else if (phase == 2)
                {
                    pm = Move(p, Tangent(p, we, wn), -0.5f * h, R);
                    phase = 3;
                }
                else apply = true;
                if (decide)
                {
                    extra += ns - 1;
                    h = dt / ns;
                    i = 0;
                    if (ns == 1)
                    {
                        pm = pmFull;
                        awe = w2Fe;
                        awn = w2Fn;
                        aw = w2Fw;
                        apply = true;
                    }
                    else
                    {
                        pm = Move(p, k1v, -0.5f * h, R);
                        phase = 3;
                    }
                }
                if (!apply) continue;
                cC = Math.Min(cC, cA * Qs(lat, z) + cB);
                V k2 = Carry(pm, p, Tangent(pm, awe, awn));
                V pn = Move(p, k2, -h, R);
                float latM, lonM, latN, lonN;
                LatLon(pm, out latM, out lonM);
                LatLon(pn, out latN, out lonN);
                float hN = HEff(latN, lonN) * Sv;
                float zN = m == 0 ? ArrivalZ0(hN, ClimateTable.ZiF(latN, Water(latN, lonN))) : Math.Min(Math.Max(z - aw * Sv * h, Math.Max(hN, 0f)), (float)RdfReference.TropopauseE);
                float zMid = 0.5f * (z + zN);
                float hM = HEff(latM, lonM) * Sv;
                float waterM = Water(latM, lonM);
                float zi = ClimateTable.ZiF(latM, waterM);
                float beta = 1f - Fm.SmoothStep(zi, zi + (float)RdfReference.BlEdgeE, zMid - hM);
                float kBl, qStar;
                BlSource(body.RequiredWeather, latM, hM, waterM, zi, Fm.Sqrt(awe * awe + awn * awn) / b[4], out kBl, out qStar);
                float a = Fm.Exp(-beta * kBl * St * h);
                float bb = (1f - a) * qStar;
                cB = cA * bb + cB;
                cA = cA * a;
                // diagnosis (P19 R3): the same row as RdfTrace's log
                if (log != null) log.Add(new double[] { j, steps[4 * j + 1] * (float)body.Lattice.PackSeconds + i * h, latN, lonN, z, zN, aw, Qs(lat, z), cC, cA, cB, ns });
                p = pn;
                lat = latN;
                lon = lonN;
                z = zN;
                i++;
                if (i < ns) phase = 2;
                else
                {
                    j++;
                    if (j < n) phase = 0;
                    else
                    {
                        j = n - 1;
                        phase = 4;
                    }
                }
            }
            oLat = lat;
            oLon = lon;
            return q / qsArr;
        }
    }
}
