using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Tests.Atmospheres.MarchLibrary
{
    // S0 package P02: the shared march library (P3-v4 2.2 L-b as amended by DECISIONS D3-P02; WP9; INTEGRATION C1, C22, C23), CPU twin.
    // - Exact limit (1): a resolved field (c_vol in {0, 1}, r = 0), also with continuous media, equals the multiplicative march
    //   T *= e^{-k Delta} with the sequential (cloud, then media) closed-form in-scatter, bit for bit.
    // - Exact limit (2): one layer with constant cover and tau, alpha = 1, no media, equals B1 with e^-tau formed as the product of the step
    //   factors, bit for bit.
    // - The library equals D3-P02's equations written literally in double on broken fields.
    // - Furnace (MISSING-METHODS M2): omega0 = omega_media = 1, J = L0 everywhere: L + T L0 = L0 within 2 % in every band, with and without
    //   media.
    // - C22 / C23 contracts: c_i and d returned, m += c_i d, J and omega0 inputs, J_cont closed form, cloud in front of media.
    [TestClass]
    public class CoverageMarchTests
    {
        private static int Bits(float x)
        {
            return BitConverter.ToInt32(BitConverter.GetBytes(x), 0);
        }

        private static void AssertBits(float expected, float actual, string what)
        {
            Assert.IsFalse(float.IsNaN(actual) || float.IsInfinity(actual), what + " not finite: " + actual);
            Assert.AreEqual(Bits(expected), Bits(actual),
                what + ": expected " + expected.ToString("R") + ", library " + actual.ToString("R"));
        }

        private static float U(Random rng, double lo, double hi)
        {
            return (float)(lo + (hi - lo) * rng.NextDouble());
        }

        private static MarchRgb RandomRgb(Random rng, double hi)
        {
            return new MarchRgb(U(rng, 0, hi), U(rng, 0, hi), U(rng, 0, hi));
        }

        // One step of a synthetic I2 ray.
        private struct SynthStep
        {
            public CoverageSample Sample;
            public float Delta, Alpha;
            public MarchRgb J;
            public ContinuousMedia Media;
        }

        // A RESOLVED synthetic I2 ray: runs of c_vol = 1 and c_vol = 0, r = 0; media in runs that overlap the clouds or not.
        private static List<SynthStep> ResolvedRay(Random rng, int n, bool media, int alphaMode)
        {
            var steps = new List<SynthStep>(n);
            bool cloudy = rng.NextDouble() < 0.5, foggy = rng.NextDouble() < 0.5;
            float k = U(rng, 0.005, 0.5);
            for (int i = 0; i < n; i++)
            {
                if (rng.NextDouble() < 0.15) { cloudy = !cloudy; k = U(rng, 0.005, 0.5); }
                if (rng.NextDouble() < 0.1) foggy = !foggy;
                var s = new SynthStep
                {
                    Sample = new CoverageSample
                    {
                        CVol = cloudy ? 1f : 0f,
                        K = cloudy ? k : U(rng, 0, 0.1),
                        R = 0f,
                        LPar = U(rng, 10, 2000),
                        Omega0 = U(rng, 0.5, 1.0),
                    },
                    Delta = U(rng, 0.25, 80),
                    // 0: alpha = 1 (one correlated segment); 1: alpha = 0 (fold every step); 2: random alpha, folds where alpha < 0.05.
                    Alpha = alphaMode == 0 ? 1f : alphaMode == 1 ? 0f : (rng.NextDouble() < 0.2 ? U(rng, 0, 0.05) : U(rng, 0, 1)),
                    J = RandomRgb(rng, 5),
                    Media = ContinuousMedia.None,
                };
                if (media && foggy)
                    s.Media = new ContinuousMedia
                    {
                        KFog = U(rng, 0, 0.02),
                        KPrecip = rng.NextDouble() < 0.5 ? 0f : U(rng, 0, 0.01),
                        WExt = U(rng, 0.3, 1.2),
                        WInsc = U(rng, 0.3, 1.2),
                        OmegaFog = U(rng, 0.5, 1.0),
                        OmegaPrecip = U(rng, 0.5, 1.0),
                        JFog = RandomRgb(rng, 3),
                        JPrecip = RandomRgb(rng, 3),
                    };
                steps.Add(s);
            }
            return steps;
        }

        // The multiplicative exponential march in float on a resolved field: per cloudy step T *= e^{-k Delta}, the factors of a correlated
        // segment collected in tSeg and moved into tFold where the segment ends (alpha < 0.05); media multiplicative; in-scatter in the
        // closed form of a homogeneous step, T (omega sigma J / k)(1 - e^{-k Delta}): the cloud first with T at the step start, then the
        // media with T after the step's cloud (sequential split, D3-P02). Records T after each step and the segment product.
        private static void PlainMarch(List<SynthStep> steps, out float[] t, out MarchRgb[] l, out float[] seg)
        {
            t = new float[steps.Count];
            l = new MarchRgb[steps.Count];
            seg = new float[steps.Count];
            float tFold = 1f, tSeg = 1f, tMedia = 1f;
            var L = new MarchRgb();
            for (int i = 0; i < steps.Count; i++)
            {
                SynthStep s = steps[i];
                if (s.Sample.CVol == 1f)
                {
                    float tPrev = tFold * tMedia * tSeg;
                    float g = CoverageMarch.Exp(-(s.Sample.K * s.Delta));
                    L = L + s.J * (tPrev * s.Sample.Omega0 * (1f - g));
                    tSeg = tSeg * g;
                }
                ContinuousMedia m = s.Media;
                float kc = m.KFog + m.WExt * m.KPrecip;
                if (kc > 0f)
                {
                    float tc = CoverageMarch.Exp(-kc * s.Delta);
                    float tSeen = tFold * tMedia * tSeg;
                    MarchRgb source = m.JFog * (m.KFog * m.OmegaFog) + m.JPrecip * (m.WInsc * m.KPrecip * m.OmegaPrecip);
                    L = L + source * (tSeen * (1f - tc) / kc);
                    tMedia = tMedia * tc;
                }
                if (s.Alpha < CoverageMarch.FoldAlpha)
                {
                    tFold = tFold * tSeg;
                    tSeg = 1f;
                }
                t[i] = tFold * tMedia * tSeg;
                l[i] = L;
                seg[i] = tSeg;
            }
        }

        private static void AssertLimitOne(int alphaMode, bool media)
        {
            Assert.IsTrue(Environment.Is64BitProcess, "bit-exact float arithmetic is asserted for the x64 JIT (SSE), not the x86 x87 JIT");
            var rng = new Random(9100 + alphaMode * 10 + (media ? 1 : 0));
            int compared = 0;
            for (int ray = 0; ray < 200; ray++)
            {
                List<SynthStep> steps = ResolvedRay(rng, 150, media, alphaMode);
                PlainMarch(steps, out float[] t, out MarchRgb[] l, out float[] seg);
                CoverageMarchState s = CoverageMarchState.Start();
                for (int i = 0; i < steps.Count; i++)
                {
                    SynthStep x = steps[i];
                    CoverageStepResult r = CoverageMarch.Step(ref s, x.Sample, x.Delta, x.Alpha, x.J, x.Media);
                    string at = "ray " + ray + " step " + i;
                    AssertBits(t[i], r.T, at + " T");
                    AssertBits(l[i].R, s.L.R, at + " L.r");
                    AssertBits(l[i].G, s.L.G, at + " L.g");
                    AssertBits(l[i].B, s.L.B, at + " L.b");
                    AssertBits(seg[i], s.E, at + " E = product of the segment's step factors");
                    if (x.Sample.CVol == 1f)
                    {
                        Assert.AreEqual(1f, r.Ci, at + " c_i");
                        AssertBits(x.Sample.K * x.Delta, r.D, at + " d = k Delta");
                    }
                    else
                        Assert.AreEqual(0f, r.Ci, at + " c_i");
                    compared++;
                }
            }
            Console.WriteLine("limit (1) alpha mode " + alphaMode + (media ? " with media" : " no media") + ": " + compared + " steps bit-exact");
        }

        [TestMethod]
        public void LimitOneResolvedFieldEqualsTheMultiplicativeMarchBitForBitOneSegment()
        {
            AssertLimitOne(0, false);
            AssertLimitOne(0, true);
        }

        [TestMethod]
        public void LimitOneResolvedFieldEqualsTheMultiplicativeMarchBitForBitFoldEveryStep()
        {
            AssertLimitOne(1, false);
            AssertLimitOne(1, true);
        }

        [TestMethod]
        public void LimitOneResolvedFieldEqualsTheMultiplicativeMarchBitForBitRandomOverlap()
        {
            AssertLimitOne(2, false);
            AssertLimitOne(2, true);
        }

        // Limit (2): one layer of constant c_vol and k (r = 0) between clear steps, alpha = 1, no media. B1: T = (1 - c) + c e^-tau with c
        // the projected cover 1 - (1 - c_vol)^(1 + Delta / L_par), d = k Delta c_vol / c and e^-tau the product of the step factors e^-d;
        // the radiance of the two-state column, L = sum c e^-tau_n omega0 J (1 - e^-d).
        [TestMethod]
        public void LimitTwoOneLayerEqualsTheTwoStateLawBitForBit()
        {
            Assert.IsTrue(Environment.Is64BitProcess, "bit-exact float arithmetic is asserted for the x64 JIT (SSE)");
            int cases = 0;
            var j = new MarchRgb(1.7f, 2.3f, 0.9f);
            const float omega0 = 0.93f;
            foreach (float cVol in new[] { 0.01f, 0.05f, 0.3f, 0.5f, 0.7f, 0.95f, 0.999f })
            foreach (float k in new[] { 0.003f, 0.05f, 0.4f, 2f })
            foreach (float delta in new[] { 0.25f, 3f, 37.5f, 150f })
            foreach (float lPar in new[] { 30f, 300f, 3000f })
            foreach (int n in new[] { 1, 7, 60 })
            {
                CoverageMarchState s = CoverageMarchState.Start();
                var clear = new CoverageSample { CVol = 0f, K = 0f, R = 0f, LPar = lPar, Omega0 = omega0 };
                var layer = new CoverageSample { CVol = cVol, K = k, R = 0f, LPar = lPar, Omega0 = omega0 };
                for (int i = 0; i < 3; i++)
                    CoverageMarch.Step(ref s, clear, delta, 1f, j, ContinuousMedia.None);

                float c = 1f - (float)Math.Pow(1f - cVol, 1f + delta / lPar);
                float d = k * delta * cVol / c;
                float g = CoverageMarch.Exp(-d);
                float eTau = 1f;
                var l = new MarchRgb();
                for (int i = 0; i < n; i++)
                {
                    CoverageStepResult r = CoverageMarch.Step(ref s, layer, delta, 1f, j, ContinuousMedia.None);
                    l = l + j * (c * eTau * omega0 * (1f - g));
                    eTau = eTau * g;
                    AssertBits(c, r.Ci, "c_i");
                    AssertBits(d, r.D, "d");
                    AssertBits(c, s.C, "C");
                    AssertBits(eTau, s.E, "E = e^-tau");
                    AssertBits(1f - c + c * eTau, r.T, "T (B1)");
                    AssertBits(l.R, s.L.R, "L.r");
                    AssertBits(l.G, s.L.G, "L.g");
                    AssertBits(l.B, s.L.B, "L.b");
                }
                CoverageStepResult after = default(CoverageStepResult);
                for (int i = 0; i < 3; i++)
                    after = CoverageMarch.Step(ref s, clear, delta, 1f, j, ContinuousMedia.None);
                AssertBits(1f - c + c * eTau, after.T, "T after the layer (B1)");
                AssertBits(l.R, s.L.R, "L after the layer");
                cases++;
            }
            Console.WriteLine("limit (2): " + cases + " layers bit-exact");
        }

        // ---- D3-P02's equations, literally, in double. ----

        private struct PlanState
        {
            public double TFold, TCont, C, E, Lr, Lg, Lb;
        }

        private static double PlanT(PlanState p)
        {
            return p.TFold * p.TCont * (1 - p.C + p.C * p.E);
        }

        private static void PlanStep(ref PlanState p, SynthStep x)
        {
            CoverageSample q = x.Sample;
            double c = Math.Max(0, Math.Min(1, (double)q.CVol));
            double ci = c <= 0 ? 0 : 1 - Math.Pow(1 - c, 1 + (double)x.Delta / q.LPar);
            double d = ci > 0 ? (double)q.K * x.Delta * c / ci : 0;
            double gd = q.R > 0 ? Math.Pow(1 + q.R * d, -1.0 / q.R) : Math.Exp(-d);
            double a = Math.Max(0, Math.Min(1, (double)x.Alpha));
            double o = a * Math.Min(p.C, ci) + (1 - a) * p.C * ci;
            double cNew = p.C + ci - o;
            double eNew = cNew > 0 ? ((p.C - o) * p.E + (o * p.E + ci - o) * gd) / cNew : 1;
            double wCloud = p.TFold * p.TCont * q.Omega0 * (o * p.E + ci - o) * (1 - gd);
            p.Lr += wCloud * x.J.R;
            p.Lg += wCloud * x.J.G;
            p.Lb += wCloud * x.J.B;
            p.C = cNew;
            p.E = eNew;
            ContinuousMedia m = x.Media;
            double kc = m.KFog + (double)m.WExt * m.KPrecip;
            if (kc > 0)
            {
                double f = p.TFold * p.TCont * (1 - p.C + p.C * p.E) * (1 - Math.Exp(-kc * x.Delta)) / kc;
                double kf = (double)m.KFog * m.OmegaFog, kp = (double)m.WInsc * m.KPrecip * m.OmegaPrecip;
                p.Lr += f * (kf * m.JFog.R + kp * m.JPrecip.R);
                p.Lg += f * (kf * m.JFog.G + kp * m.JPrecip.G);
                p.Lb += f * (kf * m.JFog.B + kp * m.JPrecip.B);
            }
            p.TCont *= Math.Exp(-kc * x.Delta);
            if (a < CoverageMarch.FoldAlpha)
            {
                p.TFold *= 1 - p.C + p.C * p.E;
                p.C = 0;
                p.E = 1;
            }
        }

        // A broken synthetic I2 ray: piecewise-constant segments of partial cover with r > 0, random overlap, media in runs.
        private static List<SynthStep> BrokenRay(Random rng, int n, bool media)
        {
            var steps = new List<SynthStep>(n);
            float c = 0f, k = 0.1f, r = 0f, lPar = 100f;
            ContinuousMedia med = ContinuousMedia.None;
            for (int i = 0; i < n; i++)
            {
                if (i == 0 || rng.NextDouble() < 0.12)
                {
                    c = rng.NextDouble() < 0.3 ? 0f : U(rng, 0.02, 1.0);
                    k = U(rng, 0.005, 0.4);
                    r = U(rng, 0, 1.5);
                    lPar = U(rng, 20, 1000);
                }
                if (media && (i == 0 || rng.NextDouble() < 0.1))
                    med = rng.NextDouble() < 0.5
                        ? ContinuousMedia.None
                        : new ContinuousMedia
                        {
                            KFog = U(rng, 0, 0.02), KPrecip = U(rng, 0, 0.01), WExt = U(rng, 0.3, 1.2), WInsc = U(rng, 0.3, 1.2),
                            OmegaFog = U(rng, 0.5, 1), OmegaPrecip = U(rng, 0.5, 1), JFog = RandomRgb(rng, 3), JPrecip = RandomRgb(rng, 3),
                        };
                steps.Add(new SynthStep
                {
                    Sample = new CoverageSample { CVol = c, K = k, R = r, LPar = lPar, Omega0 = U(rng, 0.5, 1) },
                    Delta = U(rng, 0.25, 40),
                    Alpha = rng.NextDouble() < 0.1 ? U(rng, 0, 0.05) : U(rng, 0, 1),
                    J = RandomRgb(rng, 5),
                    Media = med,
                });
            }
            return steps;
        }

        [TestMethod]
        public void TheLibraryEqualsTheD3P02EquationsOnBrokenFields()
        {
            var rng = new Random(9200);
            double worstT = 0, worstL = 0, worstState = 0;
            for (int ray = 0; ray < 300; ray++)
            {
                List<SynthStep> steps = BrokenRay(rng, 120, ray % 2 == 1);
                CoverageMarchState s = CoverageMarchState.Start();
                var p = new PlanState { TFold = 1, TCont = 1, E = 1 };
                for (int i = 0; i < steps.Count; i++)
                {
                    CoverageStepResult r = CoverageMarch.Step(ref s, steps[i].Sample, steps[i].Delta, steps[i].Alpha, steps[i].J, steps[i].Media);
                    PlanStep(ref p, steps[i]);
                    worstT = Math.Max(worstT, Math.Abs(r.T - PlanT(p)));
                    double lScale = Math.Max(Math.Max(Math.Abs(p.Lr), Math.Abs(p.Lg)), Math.Max(Math.Abs(p.Lb), 1e-3));
                    worstL = Math.Max(worstL, Math.Max(Math.Abs(s.L.R - p.Lr), Math.Max(Math.Abs(s.L.G - p.Lg), Math.Abs(s.L.B - p.Lb))) / lScale);
                    worstState = Math.Max(worstState, Math.Abs(s.C - p.C) + Math.Abs(s.E - p.E));
                }
            }
            Console.WriteLine("library vs D3-P02 equations (double): worst abs T " + worstT.ToString("E2") + ", rel L " + worstL.ToString("E2")
                              + ", |C| + |E| " + worstState.ToString("E2"));
            Assert.IsTrue(worstT < 1e-5, "T vs plan " + worstT);
            Assert.IsTrue(worstL < 1e-4, "L vs plan " + worstL);
            Assert.IsTrue(worstState < 1e-5, "state vs plan " + worstState);
        }

        // ---- Furnace (M2) per band. ----

        // The field of one synthetic ray as functions of the distance t along it.
        private sealed class Field
        {
            public Func<float, float> CVol, K, R, LPar, KFog, KPrecip;
            public float WMedia;
        }

        // A smooth profile: the sum of count Gaussian bumps, clipped at 1.
        private static Func<float, float> Bumps(Random rng, int count, double ampLo, double ampHi, double widthLo, double widthHi, float length)
        {
            var centre = new float[count];
            var width = new float[count];
            var amp = new float[count];
            for (int i = 0; i < count; i++)
            {
                centre[i] = U(rng, 0, length);
                width[i] = U(rng, widthLo, widthHi);
                amp[i] = U(rng, ampLo, ampHi);
            }
            return t =>
            {
                double sum = 0;
                for (int i = 0; i < count; i++)
                {
                    double z = (t - centre[i]) / width[i];
                    sum += amp[i] * Math.Exp(-0.5 * z * z);
                }
                return (float)Math.Min(1.0, sum);
            };
        }

        private static Func<float, float> Segments(Random rng, float length, double segLo, double segHi, Func<Random, float> value)
        {
            var ends = new List<float>();
            var values = new List<float>();
            float at = 0f;
            while (at < length)
            {
                at += U(rng, segLo, segHi);
                ends.Add(at);
                values.Add(value(rng));
            }
            return t =>
            {
                for (int i = 0; i < ends.Count; i++)
                    if (t < ends[i])
                        return values[i];
                return values[values.Count - 1];
            };
        }

        private const float RayLengthM = 6000f;

        // Bands of P3-v4 2.3 as the library sees them (it reads the realised c_vol, k, r; the band decides their statistics):
        // resolved (c in {0, 1}, r = 0), enumeration (piecewise-constant partial cover with jumps at site edges, r 0-0.5), column pyramid
        // (smooth partial cover, r 0-1), expectation (small smooth cover, r 0.5-2).
        private static Field MakeField(Random rng, string band, bool media)
        {
            var f = new Field();
            switch (band)
            {
                case "resolved":
                    f.CVol = Segments(rng, RayLengthM, 20, 400, g => g.NextDouble() < 0.5 ? 0f : 1f);
                    f.K = Segments(rng, RayLengthM, 20, 400, g => U(g, 0.02, 0.4));
                    f.R = t => 0f;
                    break;
                case "enumeration":
                    f.CVol = Segments(rng, RayLengthM, 20, 400, g => g.NextDouble() < 0.5 ? 0f : U(g, 0.05, 1));
                    f.K = Segments(rng, RayLengthM, 20, 400, g => U(g, 0.02, 0.4));
                    f.R = Segments(rng, RayLengthM, 20, 400, g => U(g, 0, 0.5));
                    break;
                case "pcp":
                {
                    f.CVol = Bumps(rng, 3, 0.2, 1.0, 100, 1500, RayLengthM);
                    float k = U(rng, 0.02, 0.3), r = U(rng, 0, 1);
                    f.K = t => k;
                    f.R = t => r;
                    break;
                }
                default:
                {
                    f.CVol = Bumps(rng, 3, 0.02, 0.4, 300, 3000, RayLengthM);
                    float k = U(rng, 0.01, 0.2), r = U(rng, 0.5, 2);
                    f.K = t => k;
                    f.R = t => r;
                    break;
                }
            }
            float lPar = U(rng, 20, 1000);
            f.LPar = t => lPar;
            if (media)
            {
                f.KFog = Segments(rng, RayLengthM, 200, 2000, g => g.NextDouble() < 0.5 ? 0f : U(g, 0, 0.02));
                f.KPrecip = Segments(rng, RayLengthM, 200, 2000, g => g.NextDouble() < 0.5 ? 0f : U(g, 0, 0.005));
                f.WMedia = U(rng, 0.5, 1);
            }
            else
            {
                f.KFog = t => 0f;
                f.KPrecip = t => 0f;
            }
            return f;
        }

        // P4-v4's step allocator rule (a) with alpha_max 0.25 on the step's own forms, floor 0.25 m, cap 200 m; the opacity of a candidate
        // length is predicted from the sample at its midpoint, the point the step then uses.
        private static float AllocateStep(Field f, float t)
        {
            float lo = 0.25f, hi = 200f;
            if (Opacity(f, t, hi) <= 0.25f)
                return hi;
            for (int i = 0; i < 30; i++)
            {
                float mid = 0.5f * (lo + hi);
                if (Opacity(f, t, mid) <= 0.25f) lo = mid; else hi = mid;
            }
            return lo;
        }

        private static float Opacity(Field f, float t, float delta)
        {
            float x = t + 0.5f * delta;
            float c = f.CVol(x), k = f.K(x), r = f.R(x), lPar = f.LPar(x);
            float ci = CoverageMarch.ProjectedCover(c, delta, lPar);
            float d = CoverageMarch.StepDepth(c, ci, k, delta, lPar);
            float kc = f.KFog(x) + f.WMedia * f.KPrecip(x);
            return 1f - (1f - ci * (1f - CoverageMarch.StepFactor(d, r))) * CoverageMarch.Exp(-kc * delta);
        }

        private static float FurnaceRay(Field f, Random rng, out int steps)
        {
            float lv = U(rng, 100, 2000), lh = U(rng, 200, 5000), cosZ = U(rng, 0, 1);
            float sinZ = (float)Math.Sqrt(1 - cosZ * cosZ);
            var l0 = MarchRgb.Grey(1f);
            CoverageMarchState s = CoverageMarchState.Start();
            float t = 0f, T = 1f;
            steps = 0;
            while (t < RayLengthM)
            {
                float delta = Math.Min(AllocateStep(f, t), RayLengthM - t);
                float mid = t + 0.5f * delta;
                var sample = new CoverageSample { CVol = f.CVol(mid), K = f.K(mid), R = f.R(mid), LPar = f.LPar(mid), Omega0 = 1f };
                var media = new ContinuousMedia
                {
                    KFog = f.KFog(mid), KPrecip = f.KPrecip(mid), WExt = f.WMedia, WInsc = f.WMedia, OmegaFog = 1f, OmegaPrecip = 1f,
                    JFog = l0, JPrecip = l0,
                };
                float alpha = CoverageMarch.OverlapAlpha(delta * cosZ, lv, delta * sinZ, lh);
                T = CoverageMarch.Step(ref s, sample, delta, alpha, l0, media).T;
                t += delta;
                steps++;
            }
            Assert.AreEqual(s.L.R, s.L.G);
            return Math.Abs(s.L.R + T * l0.R - l0.R) / l0.R;
        }

        // P3-v4 WP9 / S0 P02 done-criterion: furnace <= 2 % in EVERY band, with and without media (500 rays of 6 km per cell).
        [TestMethod]
        public void FurnaceHoldsWithinTwoPercentInEveryBandWithAndWithoutMedia()
        {
            var failures = new List<string>();
            foreach (string band in new[] { "resolved", "enumeration", "pcp", "expectation" })
            foreach (bool media in new[] { false, true })
            {
                var rng = new Random(9300 + band.Length * 7 + (media ? 1 : 0));
                var errors = new List<float>();
                long stepCount = 0;
                for (int ray = 0; ray < 500; ray++)
                {
                    Field f = MakeField(rng, band, media);
                    errors.Add(FurnaceRay(f, rng, out int n));
                    stepCount += n;
                }
                errors.Sort();
                float worst = errors[errors.Count - 1], p99 = errors[(int)(0.99 * (errors.Count - 1))], median = errors[errors.Count / 2];
                Console.WriteLine("furnace " + band + (media ? " +media" : " no media") + ": median " + (median * 100).ToString("0.00000")
                                  + " %, p99 " + (p99 * 100).ToString("0.00000") + " %, worst " + (worst * 100).ToString("0.00000") + " % ("
                                  + errors.Count + " rays, " + (stepCount / errors.Count) + " steps/ray)");
                if (!(worst <= 0.02f))
                    failures.Add(band + (media ? " +media" : "") + " worst " + (worst * 100).ToString("0.00") + " %");
            }
            Assert.AreEqual(0, failures.Count, string.Join("; ", failures));
        }

        // ---- C23 contract: Step() returns c_i and d; J and omega0 are inputs; the state holds no m. ----

        [TestMethod]
        public void StepReturnsProjectedCoverAndDepthAndMSumsTheExpectedOpticalDepth()
        {
            var rng = new Random(9400);
            List<SynthStep> steps = BrokenRay(rng, 400, false);
            CoverageMarchState s = CoverageMarchState.Start();
            double m = 0, expected = 0;
            foreach (SynthStep x in steps)
            {
                CoverageStepResult r = CoverageMarch.Step(ref s, x.Sample, x.Delta, x.Alpha, x.J, x.Media);
                double c = x.Sample.CVol;
                double ci = c <= 0 ? 0 : 1 - Math.Pow(1 - c, 1 + (double)x.Delta / x.Sample.LPar);
                Assert.AreEqual(ci, r.Ci, 1e-6, "c_i = 1 - (1 - c_vol)^(1 + Delta / L_par)");
                if (ci > 0)
                    Assert.AreEqual((double)x.Sample.K * x.Delta * c / ci, r.D, 1e-5 * Math.Max(1, r.D), "d = k Delta c_vol / c_i");
                m += r.Ci * r.D;
                expected += (double)x.Sample.K * x.Delta * c;
            }
            Assert.AreEqual(expected, m, 1e-5 * expected, "m += c_i d sums k Delta c_vol, the expected cloud optical depth");
        }

        [TestMethod]
        public void CloudLightIsTheInputJWeightedByCoverAndOmega0()
        {
            var x = new CoverageSample { CVol = 0.4f, K = 0.05f, R = 0.3f, LPar = 150f, Omega0 = 0.8f };
            var j = new MarchRgb(2f, 1f, 0.5f);
            CoverageMarchState s = CoverageMarchState.Start();
            CoverageStepResult r = CoverageMarch.Step(ref s, x, 20f, 0.7f, j, ContinuousMedia.None);
            double opacity = 1 - Math.Pow(1 + 0.3 * r.D, -1 / 0.3);
            Assert.AreEqual(j.R * r.Ci * x.Omega0 * opacity, s.L.R, 1e-6, "first step: dL = J omega0 c_i (1 - (1 + r d)^(-1/r))");
            Assert.AreEqual(j.B * r.Ci * x.Omega0 * opacity, s.L.B, 1e-6);
            Assert.AreEqual(1 - r.Ci * opacity, r.T, 1e-6, "T after the first step = 1 - c_i (1 - g_d): the light weight is the T drop");

            // Linear in omega0 and in J; zero J gives no light (no glow); identical inputs give identical outputs (pure).
            CoverageMarchState s2 = CoverageMarchState.Start();
            x.Omega0 = 0.4f;
            CoverageMarch.Step(ref s2, x, 20f, 0.7f, j, ContinuousMedia.None);
            Assert.AreEqual(s.L.R * 0.5f, s2.L.R, 1e-6f, "dL proportional to omega0");
            CoverageMarchState s3 = CoverageMarchState.Start();
            CoverageMarch.Step(ref s3, x, 20f, 0.7f, new MarchRgb(), ContinuousMedia.None);
            Assert.AreEqual(0f, s3.L.R + s3.L.G + s3.L.B, "J = 0: L = 0");
            CoverageMarchState s4 = CoverageMarchState.Start();
            CoverageStepResult r4 = CoverageMarch.Step(ref s4, x, 20f, 0.7f, j, ContinuousMedia.None);
            CoverageMarchState s5 = CoverageMarchState.Start();
            CoverageStepResult r5 = CoverageMarch.Step(ref s5, x, 20f, 0.7f, j, ContinuousMedia.None);
            Assert.AreEqual(r4.T, r5.T);
            Assert.AreEqual(s4.L.R, s5.L.R);
            Assert.AreEqual(r4.Ci, r5.Ci);
            Assert.AreEqual(r4.D, r5.D);

            // The state is {T_fold, T_cont, C, E, L} (D3-P02): no moments, no loop variable m or entry index (C23).
            var fields = typeof(CoverageMarchState).GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic
                                                              | System.Reflection.BindingFlags.Public);
            var names = new List<string>();
            foreach (var fi in fields) names.Add(fi.Name);
            names.Sort(StringComparer.Ordinal);
            Assert.AreEqual("C,E,L,TCont,TFold", string.Join(",", names));
        }

        // ---- C22 contract: continuous media attenuate AND scatter; J_cont in the closed form; the cloud in front attenuates them. ----

        [TestMethod]
        public void ContinuousMediaScatterInTheClosedFormBehindTheCloud()
        {
            var jf = new MarchRgb(1.5f, 1.0f, 0.5f);
            var jp = new MarchRgb(0.2f, 0.4f, 0.8f);
            var fog = new ContinuousMedia
            {
                KFog = 0.004f, KPrecip = 0.002f, WExt = 0.8f, WInsc = 0.6f, OmegaFog = 0.95f, OmegaPrecip = 0.9f, JFog = jf, JPrecip = jp,
            };
            var clear = new CoverageSample { CVol = 0f, K = 0f, R = 0f, LPar = 100f, Omega0 = 1f };
            const float delta = 50f;
            double srcR = 0.004 * 0.95 * 1.5 + 0.6 * 0.002 * 0.9 * 0.2;

            // Media only: L = (k_fog omega_fog J_fog + w_insc k_precip omega_precip J_precip) / k_c (1 - e^{-k_c Delta}),
            // k_c = k_fog + w_ext k_precip; T = e^{-k_c Delta}.
            CoverageMarchState s = CoverageMarchState.Start();
            CoverageStepResult r = CoverageMarch.Step(ref s, clear, delta, 1f, new MarchRgb(), fog);
            double kc = 0.004 + 0.8 * 0.002;
            double f = (1 - Math.Exp(-kc * delta)) / kc;
            Assert.AreEqual(srcR * f, s.L.R, 1e-6);
            Assert.AreEqual((0.004 * 0.95 * 0.5 + 0.6 * 0.002 * 0.9 * 0.8) * f, s.L.B, 1e-6);
            Assert.AreEqual(Math.Exp(-kc * delta), r.T, 1e-6, "T_cont = e^{-k_c Delta}");
            Assert.AreEqual(Math.Exp(-kc * delta), s.TCont, 1e-6);

            // w_ext acts only on the extinction, w_insc only on the in-scatter.
            ContinuousMedia moreExt = fog;
            moreExt.WExt = 1.6f;
            CoverageMarchState se = CoverageMarchState.Start();
            CoverageMarch.Step(ref se, clear, delta, 1f, new MarchRgb(), moreExt);
            double kc2 = 0.004 + 1.6 * 0.002;
            Assert.AreEqual(Math.Exp(-kc2 * delta), se.TCont, 1e-6);
            Assert.AreEqual(srcR * (1 - Math.Exp(-kc2 * delta)) / kc2, se.L.R, 1e-6);
            ContinuousMedia noInsc = fog;
            noInsc.WInsc = 0f;
            noInsc.KFog = 0f;
            CoverageMarchState si = CoverageMarchState.Start();
            CoverageMarch.Step(ref si, clear, delta, 1f, new MarchRgb(), noInsc);
            Assert.AreEqual(0f, si.L.R, "w_insc 0, no fog: no in-scatter");
            Assert.AreEqual(Math.Exp(-0.8 * 0.002 * delta), si.TCont, 1e-6, "but the precipitation still attenuates");

            // Behind a cloud (C = 0.6, tau = 2, r = 0, alpha = 1): the media's light is attenuated by (1 - C + C e^-tau).
            var deck = new CoverageSample { CVol = 0.6f, K = 0.02f, R = 0f, LPar = 1e30f, Omega0 = 1f };
            CoverageMarchState sb = CoverageMarchState.Start();
            CoverageMarch.Step(ref sb, deck, 100f, 1f, new MarchRgb(), ContinuousMedia.None);
            Assert.AreEqual(0.6f, sb.C, 1e-6f);
            Assert.AreEqual(Math.Exp(-2.0), sb.E, 1e-6, "E = e^-d with d = k Delta c_vol / c_i = 2 (c_i = c_vol at L_par -> infinity)");
            float lBefore = sb.L.R;
            CoverageMarch.Step(ref sb, clear, delta, 1f, new MarchRgb(), fog);
            double seen = 1 - 0.6 + 0.6 * Math.Exp(-2.0);
            Assert.AreEqual(srcR * f * seen, sb.L.R - lBefore, 1e-6);

            // Cloud and media in the SAME step: the media light is seen through the state after the step's cloud (D3-P02).
            var same = new CoverageSample { CVol = 1f, K = 0.01f, R = 0f, LPar = 100f, Omega0 = 1f };
            CoverageMarchState sc = CoverageMarchState.Start();
            CoverageMarch.Step(ref sc, same, delta, 1f, new MarchRgb(), fog);
            Assert.AreEqual(srcR * f * Math.Exp(-0.01 * delta), sc.L.R, 1e-6);

            // No media: nothing changes and nothing is divided by k_c = 0.
            CoverageMarchState sn = CoverageMarchState.Start();
            CoverageMarch.Step(ref sn, clear, delta, 1f, new MarchRgb(), ContinuousMedia.None);
            Assert.AreEqual(1f, sn.TCont);
            Assert.AreEqual(0f, sn.L.R);
        }

        // Fold() moves the current segment into T_fold without changing T; ExpectedTransmittance() is T_fold T_cont (1 - C + C E).
        [TestMethod]
        public void FoldKeepsTheTransmittance()
        {
            var rng = new Random(9500);
            List<SynthStep> steps = BrokenRay(rng, 200, true);
            CoverageMarchState s = CoverageMarchState.Start();
            foreach (SynthStep x in steps)
            {
                // alpha >= 0.05 here so the segment grows; a copy of the state is folded after every step.
                CoverageMarch.Step(ref s, x.Sample, x.Delta, Math.Max(x.Alpha, 0.05f), x.J, x.Media);
                float t = CoverageMarch.ExpectedTransmittance(s);
                CoverageMarchState folded = s;
                CoverageMarch.Fold(ref folded);
                Assert.AreEqual(t, CoverageMarch.ExpectedTransmittance(folded), 1e-6f * Math.Max(t, 1e-6f) + 1e-12f);
                Assert.AreEqual(0f, folded.C);
                Assert.AreEqual(1f, folded.E);
            }
        }

        // The step factor (1 + r d)^(-1/r) and Prop B2 for one population (the conversion helper for SunPathQuery face starts).
        [TestMethod]
        public void StepFactorAndSinglePopulationGammaMatchTheirClosedForms()
        {
            Assert.AreEqual(Math.Pow(1 + 0.5 * 2.0, -2.0), CoverageMarch.StepFactor(2f, 0.5f), 1e-6, "(1 + r d)^(-1/r)");
            Assert.AreEqual(Math.Exp(-1.5), CoverageMarch.StepFactor(1.5f, 0f), 1e-7, "r = 0: e^-d");
            Assert.AreEqual(Math.Exp(-1.5), CoverageMarch.StepFactor(1.5f, 1e-9f), 1e-6, "r -> 0: no loss of precision");
            Assert.AreEqual(1f, CoverageMarch.StepFactor(0f, 1f));
            Assert.AreEqual(0.5, CoverageMarch.Gamma(1f, 1f), 1e-6, "m 1, var 1 (nu 1): 1/2 (P3-v4 2.2 thin-Ci example form)");
            Assert.AreEqual(Math.Pow(1 + 2.0 / 4.0, -4.0), CoverageMarch.Gamma(2f, 1f), 1e-6, "m 2, var 1: nu 4");
            Assert.AreEqual(Math.Exp(-3.0), CoverageMarch.Gamma(3f, 0f), 1e-7);
            Assert.AreEqual(1f, CoverageMarch.Gamma(0f, 0f));
            // One population: StepFactor(d, r) = Gamma(d, r d^2).
            Assert.AreEqual(CoverageMarch.Gamma(0.7f, 0.3f * 0.7f * 0.7f), CoverageMarch.StepFactor(0.7f, 0.3f), 1e-6);
        }

        // NaN/Inf canaries: extreme but legal inputs keep every output finite and in range.
        [TestMethod]
        public void ExtremeInputsStayFiniteAndInRange()
        {
            var rng = new Random(9600);
            float[] covers = { 0f, 1e-30f, 1e-7f, 0.5f, 1f - 1e-7f, 1f };
            float[] ks = { 0f, 1e-9f, 0.1f, 50f, 1e4f };
            float[] deltas = { 0f, 1e-3f, 1f, 1e3f, 1e5f };
            float[] rs = { 0f, 1e-6f, 1f, 100f };
            float[] lengths = { 0f, 1e-3f, 100f, 1e30f, float.PositiveInfinity };
            float[] alphas = { 0f, 0.0499f, 0.05f, 0.5f, 1f };
            for (int ray = 0; ray < 2000; ray++)
            {
                CoverageMarchState s = CoverageMarchState.Start();
                for (int i = 0; i < 60; i++)
                {
                    var x = new CoverageSample
                    {
                        CVol = covers[rng.Next(covers.Length)], K = ks[rng.Next(ks.Length)], R = rs[rng.Next(rs.Length)],
                        LPar = lengths[rng.Next(lengths.Length)], Omega0 = 1f,
                    };
                    var media = rng.NextDouble() < 0.5 ? ContinuousMedia.None : new ContinuousMedia
                    {
                        KFog = ks[rng.Next(ks.Length)], KPrecip = ks[rng.Next(ks.Length)], WExt = 1f, WInsc = 1f, OmegaFog = 1f, OmegaPrecip = 1f,
                        JFog = MarchRgb.Grey(1f), JPrecip = MarchRgb.Grey(1f),
                    };
                    CoverageStepResult r = CoverageMarch.Step(ref s, x, deltas[rng.Next(deltas.Length)], alphas[rng.Next(alphas.Length)],
                        MarchRgb.Grey(1f), media);
                    string at = "ray " + ray + " step " + i;
                    foreach (float v in new[] { r.T, r.Ci, r.D, s.TFold, s.TCont, s.C, s.E, s.L.R })
                        Assert.IsFalse(float.IsNaN(v) || float.IsInfinity(v), at + ": non-finite value");
                    Assert.IsTrue(r.T >= 0f && r.T <= 1f + 1e-6f, at + " T " + r.T);
                    Assert.IsTrue(s.C >= 0f && s.C <= 1f && r.Ci >= 0f && r.Ci <= 1f && s.E >= 0f && s.E <= 1f, at + " cover / E");
                    Assert.IsTrue(s.L.R >= 0f, at + " radiance sign");
                }
            }
        }
    }
}
