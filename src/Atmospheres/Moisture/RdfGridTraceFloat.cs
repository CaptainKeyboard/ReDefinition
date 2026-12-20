using System;
using ReDefinition.Atmospheres.Skeleton;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE FLOAT TWIN OF THE GRIDDED GPU TRACE (ReDefinitionAtmospheresRdfGrid.compute RdfGridTrace; D-RDF-3): the same event loop as the P19
    // kernel (RdfTraceFloat: phases, step controller, quantised decisions, source / sink, last-saturation cap), the stage read from the
    // rasters (GridStage: manual bilinear, linear in time, the analytic TC term from the packed TC records), in C# float.
    // THE IN-TIME SPLIT (P2-v4 8, D-RDF-3 c): a trajectory is a State; Advance runs at most `budget` loop iterations and returns; the GPU
    // stores the same state in a buffer between dispatches. Every iteration is a pure function of the state, so the result is
    // BIT-IDENTICAL for every split pattern (one call with an unlimited budget = the unsplit trace).
    internal sealed class RdfGridTraceFloat
    {
        internal const int PhaseDone = 8;
        // the kernel's iteration guard (RdfTraceLevel's 16 384), counted over all dispatches
        internal const int Guard = 16384;

        private readonly RdfGridRaster[] byK;
        private readonly float[] b;
        private readonly SkeletonBody body;
        // the body's dynamics reference table (D-MOD-1 G1; the GPU's _RdfDyn holds (float) of the same values)
        private readonly DynamicsReferenceTable S;
        private readonly float[] steps; // per step: dt, start offset
        private readonly int n;
        private readonly float window;
        // G6: the raster lattice and its reciprocal (RdfGridLayout; the kernel's _GridSpacing)
        private readonly float spacingF, invSpacingF;

        internal RdfGridTraceFloat(SkeletonBody skeletonBody, float[] bodyConstants, RdfSchedule sch, double keyUt, Func<long, RdfGridRaster> rasters)
        {
            body = skeletonBody;
            spacingF = RdfGridLayout.SpacingF(sch);
            invSpacingF = RdfGridLayout.InvSpacingF(sch);
            S = skeletonBody.Ref;
            b = bodyConstants;
            n = sch.Steps;
            steps = new float[2 * n];
            for (int j = 0; j < n; j++)
            {
                steps[2 * j] = (float)sch.Dt[j];
                steps[2 * j + 1] = sch.StartOffset[j];
            }
            window = (float)sch.Window;
            long key = RdfGrid.KeyIndex(keyUt, sch);
            byK = new RdfGridRaster[RdfGrid.RastersPerKeyframe(sch)];
            for (int k = 0; k < byK.Length; k++)
            {
                byK[k] = rasters(key - k);
                if (byK[k] == null || byK[k].Index != key - k) throw new ArgumentException("raster " + (key - k) + " missing", "rasters");
            }
        }

        // the saturation mixing ratio in the body's column (D-MOD-1 G2; RdfTraceCommon.cginc RdfQs)
        private float Qs(float lat, float zE) { return RdfReference.SaturationQF(body.RequiredWeather, lat, zE); }
        private float Water(float la, float lo) { return (float)body.WaterAt(la, lo); }
        private float HEff(float la, float lo) { return (float)body.HEffAt(la, lo); }

        internal struct V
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

        // ONE TRAJECTORY'S STATE between dispatches (the GPU's RdfGridState record holds the same values)
        internal struct State
        {
            internal int J, Phase, Ns, I, Iter;
            internal V P, K1v, K2v, PmFull, Pm, PFull, Pq, P1, Pq2;
            internal float Lat, Lon, Z, QsArr, CC, CA, CB, H, Zeta, Tol, TolZ, W1w, Wq1, W2Fe, W2Fn, W2Fw;
            internal float Rh;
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

        // THE TC TERM of raster r at p (GrTcTerm): wind (east, north), w (body m/s incl. the Ekman share), signed zeta_TC
        private void TcTerm(RdfGridRaster r, V p, float lat, int m, float shift, out float te, out float tn, out float w, out float zetaTc)
        {
            float R = b[0], Sh = b[1], SF = b[4], WF = b[5], minWL2 = b[7], omegaE = b[10];
            float[] T = r.TcPack;
            int nC = (int)T[0];
            float t1e = 0f, t1n = 0f, t2e = 0f, t2n = 0f, t3e = 0f, t3n = 0f, wTc = 0f;
            zetaTc = 0f;
            for (int ic = 0; ic < nC; ic++)
            {
                int q = 4 + ic * RdfPackLayout.TcStride * 4;
                float ccx = T[q], ccy = T[q + 1], ccz = T[q + 2];
                if (shift != 0f) PackedSkeleton.MoveVec(b, S, ref ccx, ref ccy, ref ccz, shift);
                float hsC = T[q + 4], rmwE = T[q + 5], dpE = T[q + 6], bH = T[q + 7], win = T[q + 8];
                int bands = (int)T[q + 9];
                float kS = T[q + 10], phi0 = T[q + 11], outer = T[q + 12], rmwM = T[q + 13], reach = T[q + 14], fAbs = T[q + 15];
                float cosC, rr, bearing, gamma;
                PackedSkeleton.FrameVec(p.X, p.Y, p.Z, ccx, ccy, ccz, R, out cosC, out rr, out bearing, out gamma);
                if (cosC < Fm.Cos(Fm.Min(Fm.Pi, reach / R))) continue;
                float taper = 1f - Fm.SmoothStep((1f - (float)S.TcPressureTaper) * reach, reach, rr);
                win *= taper;
                float rn = rr / rmwM;
                float ew = (rn - 1f) / (float)S.TcEyewallWidth;
                float eyewall = (float)S.WTcEyewallE * Fm.Exp(-ew * ew);
                float eye = (float)S.WTcEyeE * (1f - Fm.SmoothStep((float)S.TcEyeIn, (float)S.TcEyeOut, rn));
                float psi = Fm.HalfPi - bearing;
                if (hsC < 0f) psi = -psi;
                float band = 0f;
                for (int kb = 0; kb < bands; kb++)
                {
                    float ampB = kb == 0 ? 1f : (float)S.TcSecondaryBandAmp;
                    float v = PackedSkeleton.LogSpiral(rr, psi, outer, kS, phi0 + Fm.TwoPi * kb / bands, (float)S.TcBandTurns * Fm.Pi, minWL2) * ampB;
                    if (v > band) band = v;
                }
                band *= Fm.SmoothStep((float)S.TcBandStartLo, (float)S.TcBandStartHi, rr / rmwM);
                wTc += win * (eyewall + eye + (m == 2 ? (float)S.TcBandJetShare : 1f) * (float)S.WTcBandE * band);
                float rE = rr * Sh;
                float vBody = PackedSkeleton.Holland(rE, rmwE, bH, dpE, fAbs, (float)S.AirDensityE) * SF * taper;
                float sg = Fm.Sin(gamma), cg = Fm.Cos(gamma);
                float tE = -cg * hsC, tN = sg * hsC;
                float inflow = (float)S.TcInflowDeg * Fm.Deg, ci = Fm.Cos(inflow), si = Fm.Sin(inflow);
                t1e += (float)S.TcLevelFactor(1) * vBody * (ci * tE - si * sg);
                t1n += (float)S.TcLevelFactor(1) * vBody * (ci * tN - si * cg);
                t2e += (float)S.TcLevelFactor(2) * vBody * tE;
                t2n += (float)S.TcLevelFactor(2) * vBody * tN;
                t3e += (float)S.TcLevelFactor(3) * vBody * tE;
                t3n += (float)S.TcLevelFactor(3) * vBody * tN;
                float rv = rE > 100f ? rE : 100f;
                float hv = 0.01f * rv;
                float rhoT = (float)S.AirDensityE;
                float v0 = PackedSkeleton.Holland(rv, rmwE, bH, dpE, fAbs, rhoT);
                float dv = (PackedSkeleton.Holland(rv + hv, rmwE, bH, dpE, fAbs, rhoT) - PackedSkeleton.Holland(rv - hv, rmwE, bH, dpE, fAbs, rhoT)) / (2f * hv);
                zetaTc += (dv + v0 / rv) * hsC * win;
            }
            if (m == 0)
            {
                te = t1e;
                tn = t1n;
            }
            else if (m == 1)
            {
                te = t2e + (t3e - t2e) * b[26];
                tn = t2n + (t3n - t2n) * b[26];
            }
            else
            {
                te = t3e;
                tn = t3n;
            }
            float fCap = 2f * omegaE * Fm.Sin((float)S.CoriolisCapDeg * Fm.Deg);
            float fE = 2f * omegaE * Fm.Sin(lat);
            float af = Fm.Max(Fm.Abs(fE), fCap);
            float ek = Fm.Sqrt((float)S.EkmanViscosityE / (2f * af));
            float hsP = lat < 0f ? -1f : 1f;
            float share = m == 0 ? 1f : (m == 1 ? 0.5f : 0f);
            w = WF * (wTc + share * ek * zetaTc * hsP);
        }

        // THE STAGE at age (GridStage): rasters k = floor(age / 600) and k + 1, linear in time, each with its TC term
        internal void Stage(float age, V p, int m, out float we, out float wn, out float w, out float zeta)
        {
            float lat, lon;
            LatLon(p, out lat, out lon);
            float u = age * invSpacingF;
            int kA = (int)Fm.Floor(u);
            float t = u - kA;
            V v = new V(0f, 0f, 0f);
            w = 0f;
            float z = 0f, zTc = 0f;
            int count = t > 0f ? 2 : 1;
            for (int q = 0; q < count; q++)
            {
                int k = kA + q;
                float wt = q == 0 ? (t > 0f ? 1f - t : 1f) : t;
                RdfGridRaster r = byK[k];
                float shift = spacingF * k - age;
                float wx, wy, wz, ww, zz;
                r.SampleF(p.X, p.Y, p.Z, m, out wx, out wy, out wz, out ww, out zz);
                v = v + new V(wx, wy, wz) * wt;
                w += ww * wt;
                z += zz * wt;
                float te, tn, tw, tz;
                TcTerm(r, p, lat, m, shift, out te, out tn, out tw, out tz);
                v = v + Tangent(p, te, tn) * wt;
                w += tw * wt;
                zTc += tz * wt;
            }
            float rr = Fm.Sqrt(p.X * p.X + p.Y * p.Y);
            V E = rr > 1e-12f ? new V(-p.Y / rr, p.X / rr, 0f) : new V(0f, 1f, 0f);
            V N = p.Cross(E);
            we = v.Dot(E);
            wn = v.Dot(N);
            zeta = z + Fm.Abs(zTc) * b[3];
        }

        // the trajectory's start (the kernel's RdfGridInit)
        internal void Init(out State s, float latA, float lonA, int m)
        {
            s = new State();
            float Sv = b[2];
            s.P = new V(Fm.Cos(latA) * Fm.Cos(lonA), Fm.Cos(latA) * Fm.Sin(lonA), Fm.Sin(latA));
            s.Lat = latA;
            s.Lon = lonA;
            float h0 = Math.Max(HEff(latA, lonA) * Sv, 0f);
            float z = m == 0 ? h0 + (float)RdfReference.BlArrivalShare * ClimateTable.ZiF(latA, Water(latA, lonA)) : Math.Max(m == 1 ? 5000f : 9000f, h0 + (float)RdfReference.LevelGroundClearE);
            s.Z = Math.Min(z, (float)RdfReference.TropopauseE);
            s.QsArr = Qs(latA, s.Z);
            s.CC = 1f;
            s.CA = 1f;
            s.CB = 0f;
            s.Ns = 1;
            s.H = steps[0];
            s.K1v = s.K2v = s.PmFull = s.Pm = s.PFull = s.Pq = s.P1 = s.Pq2 = s.P;
        }

        // Runs at most `budget` iterations; true when the trajectory is done (s.Rh holds the arrival RH)
        internal bool Advance(ref State s, int m, int budget)
        {
            float R = b[0], Sv = b[2], St = b[3], tau = b[27], lattice = b[25];
            // grid L0's texel, as the HLSL (RDF_CUBE_N); D-GF-33: was a literal 256f, which doubled the tolerance at grid L0 512
            float texelM = 0.5f * Fm.Pi * R / ReDefinition.Atmospheres.BodyParameters.L0Cube.N;
            for (int it = 0; it < budget; it++)
            {
                if (s.Phase == PhaseDone) return true;
                if (s.Iter >= Guard)
                {
                    // the unsplit kernel leaves its loop with q = 0
                    s.Rh = 0f / s.QsArr;
                    s.Phase = PhaseDone;
                    return true;
                }
                s.Iter++;
                int j = s.J;
                float dt = steps[2 * j];
                int phase = s.Phase;
                V pe = phase == 1 ? s.PmFull : (phase == 3 ? s.Pm : (phase == 5 ? s.Pq : (phase == 6 ? s.P1 : (phase == 7 ? s.Pq2 : s.P))));
                float rel = phase == 0 ? 0f : (phase == 1 ? 0.5f * dt : (phase == 2 ? s.I * s.H : (phase == 3 ? s.I * s.H + 0.5f * s.H
                    : (phase == 5 ? 0.25f * dt : (phase == 6 ? 0.5f * dt : (phase == 7 ? 0.75f * dt : dt))))));
                float we, wn, wv, zv;
                Stage(steps[2 * j + 1] * lattice + rel, pe, m, out we, out wn, out wv, out zv);
                if (phase == 4)
                {
                    float rr = RdfTraceFloat.StartRh(body.RequiredWeather, s.Lat, s.Z, Water(s.Lat, s.Lon), wv, Sv, St);
                    float q = Math.Min(s.CC, s.CA * rr * Qs(s.Lat, s.Z) + s.CB);
                    s.Rh = q / s.QsArr;
                    s.Phase = PhaseDone;
                    return true;
                }
                bool apply = false, decide = false;
                float awe = we, awn = wn, aw = wv;
                if (phase == 0)
                {
                    s.W1w = wv;
                    s.Zeta = zv;
                    s.K1v = Tangent(s.P, we, wn);
                    s.PmFull = Move(s.P, s.K1v, -0.5f * dt, R);
                    s.Phase = 1;
                }
                else if (phase == 1)
                {
                    s.W2Fe = we;
                    s.W2Fn = wn;
                    s.W2Fw = wv;
                    s.K2v = Carry(s.PmFull, s.P, Tangent(s.PmFull, we, wn));
                    float dk = (s.K2v - s.K1v).Length;
                    s.Tol = (float)RdfReference.StepTolTexel * texelM * dt / window;
                    s.TolZ = (float)RdfReference.StepTolZE * dt / window;
                    float dzGate = Math.Abs(wv - s.W1w) * Sv * dt;
                    s.Ns = Count(dt * Math.Max(s.Zeta, zv) / ((float)RdfReference.VortexStepShare * 4f * Fm.Pi));
                    if (Quantise(dk * dt / ((float)RdfReference.StepGate * s.Tol)) > 1f || Quantise(dzGate / ((float)RdfReference.StepGate * s.TolZ)) > 1f)
                    {
                        s.PFull = Move(s.P, s.K2v, -dt, R);
                        s.Pq = Move(s.P, s.K1v, -0.25f * dt, R);
                        s.Phase = 5;
                    }
                    else decide = true;
                }
                else if (phase == 5)
                {
                    s.Wq1 = wv;
                    s.P1 = Move(s.P, Carry(s.Pq, s.P, Tangent(s.Pq, we, wn)), -0.5f * dt, R);
                    s.Phase = 6;
                }
                else if (phase == 6)
                {
                    s.Pq2 = Move(s.P1, Tangent(s.P1, we, wn), -0.25f * dt, R);
                    s.Phase = 7;
                }
                else if (phase == 7)
                {
                    V p2 = Move(s.P1, Carry(s.Pq2, s.P1, Tangent(s.Pq2, we, wn)), -0.5f * dt, R);
                    float e = Fm.Atan2(s.PFull.Cross(p2).Length, s.PFull.Dot(p2)) * R;
                    s.Ns = Math.Max(s.Ns, Count(Fm.Sqrt(4f * e / (3f * s.Tol))));
                    float ez = Math.Abs(s.W2Fw - 0.5f * (s.Wq1 + wv)) * Sv * dt;
                    s.Ns = Math.Max(s.Ns, Count(Fm.Sqrt(4f * ez / (3f * s.TolZ))));
                    decide = true;
                }
                else if (phase == 2)
                {
                    s.Pm = Move(s.P, Tangent(s.P, we, wn), -0.5f * s.H, R);
                    s.Phase = 3;
                }
                else apply = true;
                if (decide)
                {
                    s.H = dt / s.Ns;
                    s.I = 0;
                    if (s.Ns == 1)
                    {
                        s.Pm = s.PmFull;
                        awe = s.W2Fe;
                        awn = s.W2Fn;
                        aw = s.W2Fw;
                        apply = true;
                    }
                    else
                    {
                        s.Pm = Move(s.P, s.K1v, -0.5f * s.H, R);
                        s.Phase = 3;
                    }
                }
                if (!apply) continue;
                float h = s.H;
                s.CC = Math.Min(s.CC, s.CA * Qs(s.Lat, s.Z) + s.CB);
                V k2 = Carry(s.Pm, s.P, Tangent(s.Pm, awe, awn));
                V pn = Move(s.P, k2, -h, R);
                float latM, lonM, latN, lonN;
                LatLon(s.Pm, out latM, out lonM);
                LatLon(pn, out latN, out lonN);
                float hN = HEff(latN, lonN) * Sv;
                // P21C-A2 step 2: level 0 stays in the BL (RdfTrace)
                float zN = m == 0 ? RdfTraceFloat.ArrivalZ0(hN, ClimateTable.ZiF(latN, Water(latN, lonN)))
                    : Math.Min(Math.Max(s.Z - aw * Sv * h, Math.Max(hN, 0f)), (float)RdfReference.TropopauseE);
                float zMid = 0.5f * (s.Z + zN);
                float hM = HEff(latM, lonM) * Sv;
                float waterM = Water(latM, lonM);
                float zi = ClimateTable.ZiF(latM, waterM);
                float beta = 1f - Fm.SmoothStep(zi, zi + (float)RdfReference.BlEdgeE, zMid - hM);
                float kBl, qStar;
                RdfTraceFloat.BlSource(body.RequiredWeather, latM, hM, waterM, zi, Fm.Sqrt(awe * awe + awn * awn) / b[4], out kBl, out qStar);
                float a = Fm.Exp(-beta * kBl * St * h);
                float bb = (1f - a) * qStar;
                s.CB = s.CA * bb + s.CB;
                s.CA = s.CA * a;
                s.P = pn;
                s.Lat = latN;
                s.Lon = lonN;
                s.Z = zN;
                s.I++;
                if (s.I < s.Ns) s.Phase = 2;
                else
                {
                    s.J++;
                    if (s.J < n) s.Phase = 0;
                    else
                    {
                        s.J = n - 1;
                        s.Phase = 4;
                    }
                }
            }
            return s.Phase == PhaseDone;
        }

        // the unsplit trace (one call with an unlimited budget)
        internal float Trace(float latA, float lonA, int m)
        {
            State s;
            Init(out s, latA, lonA, m);
            Advance(ref s, m, int.MaxValue);
            return s.Rh;
        }
    }

    // the time constants of the raster stage in float (the HLSL's _GridSpacing x / y: a multiply by the reciprocal in both); G6: the
    // schedule's raster lattice (Kerbin 600 s), the reciprocal rounded once from double
    internal static class RdfGridLayout
    {
        internal static float SpacingF(RdfSchedule sch) { return (float)RdfGrid.RasterSpacing(sch); }
        internal static float InvSpacingF(RdfSchedule sch) { return (float)(1.0 / RdfGrid.RasterSpacing(sch)); }
    }
}
