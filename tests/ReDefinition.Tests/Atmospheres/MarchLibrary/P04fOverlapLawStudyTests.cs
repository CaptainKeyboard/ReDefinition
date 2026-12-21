using System;
using System.Collections.Generic;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.MarchLibrary;

namespace ReDefinition.Tests.Atmospheres.MarchLibrary
{
    // S0 package P04f (overlap law, D3-P02 open e3), PHASE 1 STUDY COPY - not production code. A float transcription of the candidate Step()
    // of .local/work/s0/P04f-STUDY.md: the union of the cloudy set follows the step's union factor q (q = prod over sites of
    // (1 - S_s(end)) / (1 - S_s(start)), S_s the site's clipped shadow share; 1 - C' = (1 - C) q), no overlap alpha, no fold; the cloudy
    // set is held as two populations (the last step's cloudy set A with mean transmittance Ea, the rest of the cloudy set with Ei), the
    // part of A that leaves it takes the oldest sub-rays' transmittance (uniform-age closure). Everything else is D3-P02's Step(): the
    // light weight is the step's transmittance drop, media after the step's cloud.
    // Checked here in float (x64 JIT): D3-P02's exact limit (1) (resolved field, also with media) bit for bit against the plain
    // multiplicative march; limit (2) restated for q (one layer of constant cover entering at once: q = 1 - c at its first step, 1 after)
    // bit for bit against B1; the furnace (omega0 = omega_media = 1, J = L0) on broken fields.
    // Study: guards a study copy the product does not run; D-GF-89.
    [TestClass, TestCategory("Explore")]
    public class P04fOverlapLawStudyTests
    {
        internal struct StudyState
        {
            internal float TCont, C, A, Ea, Ei;
            internal MarchRgb L;

            internal static StudyState Start()
            {
                return new StudyState { TCont = 1f, Ea = 1f, Ei = 1f };
            }

            internal float T()
            {
                return TCont * ((1f - C) + A * Ea + (C - A) * Ei);
            }
        }

        // Uniform-age closure: Ea = (1 - e^-x) / x -> e^-x (Newton in double; the shader form is a fitted rational, not studied here).
        internal static float OldestTransmittance(float ea)
        {
            double e = Math.Min(Math.Max(ea, 1e-9), 1.0);
            if (e >= 1.0 - 1e-12)
                return 1f;
            double x = e < 0.5 ? 1.0 / e : 2.0 * (1.0 - e);
            for (int i = 0; i < 40; i++)
            {
                double g = (1.0 - Math.Exp(-x)) - e * x;
                double d = Math.Exp(-x) - e;
                if (Math.Abs(d) < 1e-300)
                    break;
                double xn = x - g / d;
                if (xn <= 0)
                    xn = 0.5 * x;
                x = xn;
            }
            return (float)Math.Exp(-x);
        }

        internal static void Step(ref StudyState s, float c, float k, float r, float q, float delta, float omega0, MarchRgb j,
            ContinuousMedia media, out float ciOut, out float dOut)
        {
            float cv = CoverageMarch.Clamp01(c);
            float qq = CoverageMarch.Clamp01(q);
            float ci = cv >= 1f ? 1f : 1f - (1f - cv) * qq;
            float cRaw = 1f - (1f - s.C) * qq;
            if (ci > cRaw)
                ci = cRaw;
            float d = ci > 0f ? k * delta * cv / ci : 0f;
            float oMax = Math.Min(s.C, ci);
            float o = s.C + ci - cRaw;
            o = oMax == s.C * ci ? oMax : (o < 0f ? 0f : (o > oMax ? oMax : o));
            float cNew = CoverageMarch.Clamp01(s.C + ci - o);
            float g = CoverageMarch.StepFactor(d, r);

            // overlap from the active set first (consecutive slices of the same sites), the rest from the inactive cloudy set
            float oa = Math.Min(Math.Min(s.A, ci), o);
            float oi = Math.Min(o - oa, Math.Max(s.C - s.A, 0f));
            oa = o - oi;
            float xOut = Math.Max(s.A - oa, 0f);
            float eOut = s.Ea, eCont = s.Ea;
            if (xOut > 0f && oa > 0f)
            {
                float aea = s.A * s.Ea;
                float lo = Math.Max(0f, (aea - oa) / xOut);
                float hi = Math.Min(1f, aea / xOut);
                float eo = OldestTransmittance(s.Ea);
                eOut = eo < lo ? lo : (eo > hi ? hi : eo);
                eCont = (aea - xOut * eOut) / oa;
            }
            float tPre = s.TCont;
            if (ci > 0f)
            {
                float w = tPre * (oa * eCont + oi * s.Ei + (ci - o));
                s.L = s.L + j * (w * omega0 * (1f - g));
            }
            // per part (weights over the new set), as D3-P02's library, so that the exact limits hold bit for bit
            float eaNew = ci > 0f ? (oa / ci) * eCont * g + (oi / ci) * s.Ei * g + ((ci - o) / ci) * g : 1f;
            float rest = cNew - ci;
            float eiNew = rest > 0f ? (xOut / rest) * eOut + ((s.C - s.A - oi) / rest) * s.Ei : 1f;
            s.C = cNew;
            s.A = ci;
            s.Ea = CoverageMarch.Clamp01(eaNew);
            s.Ei = CoverageMarch.Clamp01(eiNew);

            float kc = media.KFog + media.WExt * media.KPrecip;
            if (kc > 0f)
            {
                float tc = CoverageMarch.Exp(-kc * delta);
                float tSeen = tPre * ((1f - s.C) + s.A * s.Ea + (s.C - s.A) * s.Ei);
                MarchRgb source = media.JFog * (media.KFog * media.OmegaFog) + media.JPrecip * (media.WInsc * media.KPrecip * media.OmegaPrecip);
                s.L = s.L + source * (tSeen * (1f - tc) / kc);
                s.TCont = s.TCont * tc;
            }
            ciOut = ci;
            dOut = d;
        }

        private static int Bits(float x)
        {
            return BitConverter.ToInt32(BitConverter.GetBytes(x), 0);
        }

        private static void AssertBits(float expected, float actual, string what)
        {
            Assert.IsFalse(float.IsNaN(actual) || float.IsInfinity(actual), what + " not finite: " + actual);
            Assert.AreEqual(Bits(expected), Bits(actual), what + ": expected " + expected.ToString("R") + ", study " + actual.ToString("R"));
        }

        private static float U(Random rng, double lo, double hi)
        {
            return (float)(lo + (hi - lo) * rng.NextDouble());
        }

        private static MarchRgb RandomRgb(Random rng, double hi)
        {
            return new MarchRgb(U(rng, 0, hi), U(rng, 0, hi), U(rng, 0, hi));
        }

        private static ContinuousMedia RandomMedia(Random rng, bool on, bool furnace)
        {
            if (!on)
                return ContinuousMedia.None;
            return new ContinuousMedia
            {
                KFog = U(rng, 0, 0.02),
                KPrecip = rng.NextDouble() < 0.5 ? 0f : U(rng, 0, 0.01),
                WExt = furnace ? 1f : U(rng, 0.3, 1.2),
                WInsc = furnace ? 1f : U(rng, 0.3, 1.2),
                OmegaFog = furnace ? 1f : U(rng, 0.5, 1.0),
                OmegaPrecip = furnace ? 1f : U(rng, 0.5, 1.0),
                JFog = furnace ? MarchRgb.Grey(1f) : RandomRgb(rng, 3),
                JPrecip = furnace ? MarchRgb.Grey(1f) : RandomRgb(rng, 3),
            };
        }

        // Limit (1): resolved field (c in {0, 1}; the union factor q = 0 at a cloudy step, 1 at a clear one), with and without media, equals
        // the plain multiplicative march (cloud first with T at the step start, then media with T after the step's cloud) bit for bit.
        [TestMethod]
        public void StudyLimitOneResolvedFieldBitForBit()
        {
            Assert.IsTrue(Environment.Is64BitProcess, "bit-exact float arithmetic is asserted for the x64 JIT (SSE)");
            foreach (bool withMedia in new[] { false, true })
            {
                var rng = new Random(4400 + (withMedia ? 1 : 0));
                int compared = 0;
                for (int ray = 0; ray < 200; ray++)
                {
                    StudyState s = StudyState.Start();
                    float tMedia = 1f, tSeg = 1f;
                    var plainL = new MarchRgb();
                    bool cloudy = rng.NextDouble() < 0.5, foggy = rng.NextDouble() < 0.5;
                    float k = U(rng, 0.005, 0.5);
                    for (int i = 0; i < 150; i++)
                    {
                        if (rng.NextDouble() < 0.15) { cloudy = !cloudy; k = U(rng, 0.005, 0.5); }
                        if (rng.NextDouble() < 0.1) foggy = !foggy;
                        float delta = U(rng, 0.25, 80);
                        float omega0 = U(rng, 0.5, 1.0);
                        MarchRgb j = RandomRgb(rng, 5);
                        ContinuousMedia m = RandomMedia(rng, withMedia && foggy, false);
                        float kk = cloudy ? k : U(rng, 0, 0.1);
                        // plain march
                        if (cloudy)
                        {
                            float tPrev = tMedia * tSeg;
                            float gp = CoverageMarch.Exp(-(kk * delta));
                            plainL = plainL + j * (tPrev * omega0 * (1f - gp));
                            tSeg = tSeg * gp;
                        }
                        float kc = m.KFog + m.WExt * m.KPrecip;
                        if (kc > 0f)
                        {
                            float tc = CoverageMarch.Exp(-kc * delta);
                            float tSeen = tMedia * tSeg;
                            MarchRgb source = m.JFog * (m.KFog * m.OmegaFog) + m.JPrecip * (m.WInsc * m.KPrecip * m.OmegaPrecip);
                            plainL = plainL + source * (tSeen * (1f - tc) / kc);
                            tMedia = tMedia * tc;
                        }
                        Step(ref s, cloudy ? 1f : 0f, kk, 0f, cloudy ? 0f : 1f, delta, omega0, j, m, out float ci, out float d);
                        string at = "ray " + ray + " step " + i;
                        AssertBits(tMedia * tSeg, s.T(), at + " T");
                        AssertBits(plainL.R, s.L.R, at + " L.r");
                        AssertBits(plainL.G, s.L.G, at + " L.g");
                        AssertBits(plainL.B, s.L.B, at + " L.b");
                        if (cloudy)
                            AssertBits(kk * delta, d, at + " d");
                        compared++;
                    }
                }
                Console.WriteLine("study limit (1)" + (withMedia ? " with media" : " no media") + ": " + compared + " steps bit-exact");
            }
        }

        // Limit (2) restated for q: one layer of constant cover c (k constant, r = 0) that enters at once (q = 1 - c at its first step, 1
        // after; no sweep), between clear steps, no media: B1 with the layer cover c~ = 1 - (1 - c) (float), d = k Delta c / c~, e^-tau the
        // product of the step factors, L = sum c~ e^-tau_n omega0 J (1 - e^-d), bit for bit.
        [TestMethod]
        public void StudyLimitTwoOneLayerBitForBit()
        {
            Assert.IsTrue(Environment.Is64BitProcess, "bit-exact float arithmetic is asserted for the x64 JIT (SSE)");
            int cases = 0;
            var j = new MarchRgb(1.7f, 2.3f, 0.9f);
            const float omega0 = 0.93f;
            foreach (float cVol in new[] { 0.01f, 0.05f, 0.3f, 0.5f, 0.7f, 0.95f, 0.999f })
            foreach (float k in new[] { 0.003f, 0.05f, 0.4f, 2f })
            foreach (float delta in new[] { 0.25f, 3f, 37.5f, 150f })
            foreach (int n in new[] { 1, 7, 60 })
            {
                StudyState s = StudyState.Start();
                for (int i = 0; i < 3; i++)
                    Step(ref s, 0f, 0f, 0f, 1f, delta, omega0, j, ContinuousMedia.None, out _, out _);
                float c = 1f - (1f - cVol);
                float d = k * delta * cVol / c;
                float g = CoverageMarch.Exp(-d);
                float eTau = 1f;
                var l = new MarchRgb();
                for (int i = 0; i < n; i++)
                {
                    Step(ref s, cVol, k, 0f, i == 0 ? 1f - cVol : 1f, delta, omega0, j, ContinuousMedia.None, out float ci, out float dd);
                    l = l + j * (c * eTau * omega0 * (1f - g));
                    eTau = eTau * g;
                    AssertBits(c, ci, "c_i");
                    AssertBits(d, dd, "d");
                    AssertBits(c, s.C, "C");
                    AssertBits(1f - c + c * eTau, s.T(), "T (B1)");
                    AssertBits(l.R, s.L.R, "L.r");
                    AssertBits(l.G, s.L.G, "L.g");
                    AssertBits(l.B, s.L.B, "L.b");
                }
                for (int i = 0; i < 3; i++)
                    Step(ref s, 0f, 0f, 0f, 1f, delta, omega0, j, ContinuousMedia.None, out _, out _);
                AssertBits(1f - c + c * eTau, s.T(), "T after the layer (B1)");
                AssertBits(l.R, s.L.R, "L after the layer");
                cases++;
            }
            Console.WriteLine("study limit (2): " + cases + " layers bit-exact");
        }

        // ---- C# float twin of the player's CsShadowShare (S0OverlapLaw.cginc), same operations in the same order (check change 5). ----

        private struct CsMap
        {
            internal float Cx, Cy, R0x, R0y, R1x, R1y, Inv, Stretch;
        }

        // Sutherland-Hodgman clip of the polygon (vx, vy, n) by a x + b y + c >= 0 into fixed arrays (at most n + 1 vertices).
        private static int CsClipPoly(float[] vx, float[] vy, int n, float[] hp, float[] ox, float[] oy)
        {
            int m = 0;
            for (int i = 0; i < n; i++)
            {
                int j = i + 1 < n ? i + 1 : 0;
                float fi = hp[0] * vx[i] + hp[1] * vy[i] + hp[2];
                float fj = hp[0] * vx[j] + hp[1] * vy[j] + hp[2];
                if (fi >= 0f)
                {
                    ox[m] = vx[i];
                    oy[m] = vy[i];
                    m++;
                }
                if ((fi >= 0f) != (fj >= 0f))
                {
                    float t = fi / (fi - fj);
                    ox[m] = vx[i] + t * (vx[j] - vx[i]);
                    oy[m] = vy[i] + t * (vy[j] - vy[i]);
                    m++;
                }
            }
            return m;
        }

        // 1/2 (dphi - sin dphi) of the circular segment of a unit-disc arc of angle dphi in [0, 2 pi) (series below 0.1).
        private static float CsSegmentArea(float dphi)
        {
            float d2 = dphi * dphi;
            return dphi < 0.1f ? dphi * d2 * (1f / 12f - d2 / 240f) : 0.5f * (dphi - (float)Math.Sin(dphi));
        }

        // Area (unit-disc frame) of disc n polygon (ux, uy, n; CCW) by Green's theorem about o: inside parts of the edges as 1/2 cross(p - o,
        // q - o), each arc inside the polygon as its chord plus its circular segment (arcs from an exit point to the next entry point).
        private static float CsDiscPolygon(float[] ux, float[] uy, int n, float ox, float oy)
        {
            float sum = 0f;
            bool pending = false, haveFirst = false, any = false;
            float px0 = 0f, py0 = 0f, fx = 0f, fy = 0f;
            bool vertexInside = false;
            for (int i = 0; i < n; i++)
            {
                int j = i + 1 < n ? i + 1 : 0;
                float ax = ux[i], ay = uy[i], dx = ux[j] - ax, dy = uy[j] - ay;
                if (ax * ax + ay * ay <= 1f) vertexInside = true;
                float a2 = dx * dx + dy * dy;
                float b2 = ax * dx + ay * dy;
                float c2 = ax * ax + ay * ay - 1f;
                float disc = b2 * b2 - a2 * c2;
                if (!(a2 > 1e-30f) || !(disc > 0f)) continue;
                float sq = (float)Math.Sqrt(disc);
                float t1 = (-b2 - sq) / a2, t2 = (-b2 + sq) / a2;
                if (t2 <= 0f || t1 >= 1f) continue;
                float s1 = Math.Max(t1, 0f), s2 = Math.Min(t2, 1f);
                float r1x = ax + s1 * dx, r1y = ay + s1 * dy, r2x = ax + s2 * dx, r2y = ay + s2 * dy;
                sum += 0.5f * ((r1x - ox) * (r2y - oy) - (r1y - oy) * (r2x - ox));
                any = true;
                if (t1 > 0f)
                {
                    // entry at r1
                    if (pending) sum += CsArc(px0, py0, r1x, r1y, ox, oy);
                    else if (!haveFirst)
                    {
                        haveFirst = true;
                        fx = r1x;
                        fy = r1y;
                    }
                    pending = false;
                }
                if (t2 < 1f)
                {
                    pending = true;
                    px0 = r2x;
                    py0 = r2y;
                }
            }
            if (pending && haveFirst) sum += CsArc(px0, py0, fx, fy, ox, oy);
            if (!any && !vertexInside)
            {
                // no edge meets the disc: the disc wholly inside the polygon (its centre inside) or disjoint
                bool centreInside = true;
                for (int i = 0; i < n; i++)
                {
                    int j = i + 1 < n ? i + 1 : 0;
                    if ((ux[j] - ux[i]) * (0f - uy[i]) - (uy[j] - uy[i]) * (0f - ux[i]) < 0f) centreInside = false;
                }
                sum = centreInside && n >= 3 ? (float)Math.PI : 0f;
            }
            return sum;
        }

        private static float CsArc(float ax, float ay, float bx, float by, float ox, float oy)
        {
            float dphi = ReDefinition.Atmospheres.Sites.CumulusSiteKernel.Atan2(ax * by - ay * bx, ax * bx + ay * by);
            if (dphi < 0f) dphi += 2f * (float)Math.PI;
            return 0.5f * ((ax - ox) * (by - oy) - (ay - oy) * (bx - ox)) + CsSegmentArea(dphi);
        }

        // World area of the ellipse (map m) inside box n hpA n hpB: exact shortcuts (the box lies within rho = sqrt(2) h stretch of its mapped
        // centre: wholly outside -> 0, wholly inside -> the polygon's area), else the box-centred Green sum in the unit-disc frame.
        private static float CsClippedArea(CsMap m, float bcx, float bcy, float h, float[] hpA, float[] hpB)
        {
            float mx = m.R0x * (bcx - m.Cx) + m.R0y * (bcy - m.Cy), my = m.R1x * (bcx - m.Cx) + m.R1y * (bcy - m.Cy);
            float len = (float)Math.Sqrt(mx * mx + my * my);
            float rho = 1.41421356f * h * m.Stretch;
            if (len >= 1f + rho) return 0f;
            float[] vx = { bcx - h, bcx + h, bcx + h, bcx - h }, vy = { bcy - h, bcy - h, bcy + h, bcy + h };
            float[] ax = new float[5], ay = new float[5], bx = new float[6], by = new float[6];
            int na = CsClipPoly(vx, vy, 4, hpA, ax, ay);
            int nb = CsClipPoly(ax, ay, na, hpB, bx, by);
            if (nb < 3) return 0f;
            float r;
            if (len + rho <= 1f)
            {
                r = 0f;
                for (int i = 0; i < nb; i++)
                {
                    int j = i + 1 < nb ? i + 1 : 0;
                    r += 0.5f * ((bx[i] - bcx) * (by[j] - bcy) - (by[i] - bcy) * (bx[j] - bcx));
                }
            }
            else
            {
                float[] ux = new float[6], uy = new float[6];
                for (int i = 0; i < nb; i++)
                {
                    float dx = bx[i] - m.Cx, dy = by[i] - m.Cy;
                    ux[i] = m.R0x * dx + m.R0y * dy;
                    uy[i] = m.R1x * dx + m.R1y * dy;
                }
                r = CsDiscPolygon(ux, uy, nb, mx, my) * m.Inv;
            }
            return r;
        }

        internal static float CsShadowShare(float relx, float rely, float w, float z, float dxr, float dyr, float dzr, float cs, float sn,
            float A, float B, float baseM, float topM, float centreM, float V)
        {
            float zlo, zhi;
            if (dzr < 0f)
            {
                zlo = Math.Max(z, baseM);
                zhi = topM;
            }
            else
            {
                zlo = baseM;
                zhi = Math.Min(z, topM);
            }
            float r = 0f;
            if (zhi > zlo && Math.Abs(dzr) > 1e-6f && A > 1e-6f && B > 1e-6f && V > 1e-6f && w > 1e-6f)
            {
                float iA2 = 1f / (A * A), iB2 = 1f / (B * B), iV2 = 1f / (V * V);
                float qxx = cs * cs * iA2 + sn * sn * iB2, qyy = sn * sn * iA2 + cs * cs * iB2, qxy = cs * sn * (iA2 - iB2);
                float nx = qxx * dxr + qxy * dyr, ny = qxy * dxr + qyy * dyr;
                float dqd = dxr * nx + dyr * ny + dzr * dzr * iV2;
                float k = -dzr / dqd;
                float hz = k * ((z - centreM) * dzr * iV2) + z;
                float[] hpLo = { k * nx, k * ny, hz - zlo };
                float[] hpHi = { -k * nx, -k * ny, zhi - hz };
                float h = 0.5f * w;
                // Sigma by Sherman-Morrison without cancellation: P^-1 = Q_hh^-1 + D_h D_h^T V^2 / D_z^2
                float s2 = V * V / (dzr * dzr);
                float A2 = A * A, B2 = B * B;
                float ixx = cs * cs * A2 + sn * sn * B2 + s2 * dxr * dxr;
                float iyy = sn * sn * A2 + cs * cs * B2 + s2 * dyr * dyr;
                float ixy = cs * sn * (A2 - B2) + s2 * dxr * dyr;
                float da = dxr * cs + dyr * sn, dp = -dxr * sn + dyr * cs;
                float detI = A2 * B2 + s2 * (B2 * da * da + A2 * dp * dp);
                float pxx = iyy / detI, pxy = -ixy / detI;
                float scx = (z - centreM) / dzr * dxr, scy = (z - centreM) / dzr * dyr;
                float ex = (float)Math.Sqrt(ixx), ey = (float)Math.Sqrt(iyy);
                if (Math.Abs(relx - scx) < h + ex && Math.Abs(rely - scy) < h + ey)
                {
                    float l11 = (float)Math.Sqrt(pxx);
                    float l21 = pxy / l11;
                    float l22 = 1f / (float)Math.Sqrt(detI * pxx);
                    // largest stretch: 1 / smallest semi-axis = sqrt(largest eigenvalue of P) = 1 / sqrt(smallest eigenvalue of P^-1)
                    float tr = ixx + iyy, dd = (float)Math.Sqrt(0.25f * (ixx - iyy) * (ixx - iyy) + ixy * ixy);
                    float lmin = Math.Max(detI / (0.5f * tr + dd), 1e-30f);
                    float stretch = 1f / (float)Math.Sqrt(lmin);
                    var m = new CsMap { Cx = scx, Cy = scy, R0x = l11, R0y = l21, R1x = 0f, R1y = l22, Inv = (float)Math.Sqrt(detI), Stretch = stretch };
                    float total = CsClippedArea(m, relx, rely, h, hpLo, hpHi);
                    for (int j = 0; j < 2; j++)
                    {
                        float zk = j == 0 ? zhi : zlo;
                        float tk = (zk - centreM) / V;
                        float kk = (float)Math.Sqrt(Math.Max(0f, 1f - tk * tk));
                        if (kk > 1e-6f)
                        {
                            var e = new CsMap
                            {
                                Cx = (z - zk) / dzr * dxr, Cy = (z - zk) / dzr * dyr, R0x = cs / (A * kk), R0y = sn / (A * kk), R1x = -sn / (B * kk),
                                R1y = cs / (B * kk), Inv = A * B * kk * kk, Stretch = 1f / (Math.Min(A, B) * kk),
                            };
                            float[] hp = j == 0 ? new[] { k * nx, k * ny, hz - zhi } : new[] { -hpLo[0], -hpLo[1], -hpLo[2] };
                            total += CsClippedArea(e, relx, rely, h, hp, new[] { 0f, 0f, 1f });
                        }
                    }
                    r = Math.Min(Math.Max(total / (w * w), 0f), 1f);
                }
            }
            return r;
        }

        // The twin against the double closed form (.local/work/s0/p04f/p04f-shadow-table.txt, written by gen_table.py from shadow.py, which
        // is checked against Monte Carlo): site-relative float inputs formed as in the march (box minus site in float), |dS| <= 5e-5.
        [TestMethod]
        public void StudyShadowShareTwinMatchesTheClosedFormTable()
        {
            string root = RepoRoot.Find(".local", "work", "s0", "p04f", "p04f-shadow-table.txt");
            if (root == null)
                Assert.Inconclusive("study table not present (.local/work/s0/p04f/p04f-shadow-table.txt, local study data)");
            string[] lines = System.IO.File.ReadAllLines(System.IO.Path.Combine(root, ".local", "work", "s0", "p04f", "p04f-shadow-table.txt"));
            double worst = 0, sum = 0, worstAbs = 0, worstAbsSmallW = 0;
            int n = 0, over = 0, overAbs = 0;
            foreach (string line in lines)
            {
                if (line.StartsWith("#") || line.Trim().Length == 0) continue;
                string[] f = line.Split(' ');
                Func<int, double> v = i => double.Parse(f[i], System.Globalization.CultureInfo.InvariantCulture);
                // site-relative inputs formed in double, then float (the transcription; the checker's site-relative bar 5e-5)
                float relx = (float)(v(2) - v(0)), rely = (float)(v(3) - v(1));
                float s = CsShadowShare(relx, rely, (float)v(13), (float)v(12), (float)v(14), (float)v(15), (float)v(16), (float)v(6), (float)v(7),
                    (float)v(4), (float)v(5), (float)v(8), (float)v(9), (float)v(10), (float)v(11));
                double d = Math.Abs(s - v(17));
                worst = Math.Max(worst, d);
                sum += d;
                if (d > 5e-5)
                {
                    over++;
                    Console.WriteLine("  over: dS " + d.ToString("E2") + " S " + v(17).ToString("F5") + " w " + v(13).ToString("F2") + " Dz " +
                                      v(16).ToString("F3") + " A " + v(4).ToString("F1") + " V " + v(11).ToString("F1") + " z-base " +
                                      (v(12) - v(8)).ToString("F1"));
                }
                // box minus site formed in float from absolute float positions (the march's input precision at 1e4 m magnitudes): reported
                float relxF = (float)v(2) - (float)v(0), relyF = (float)v(3) - (float)v(1);
                float sF = CsShadowShare(relxF, relyF, (float)v(13), (float)v(12), (float)v(14), (float)v(15), (float)v(16), (float)v(6), (float)v(7),
                    (float)v(4), (float)v(5), (float)v(8), (float)v(9), (float)v(10), (float)v(11));
                double dF = Math.Abs(sF - v(17));
                worstAbs = Math.Max(worstAbs, dF);
                if (v(13) < 5.0) worstAbsSmallW = Math.Max(worstAbsSmallW, dF);
                if (dF > 5e-5) overAbs++;
                n++;
            }
            Console.WriteLine("study twin (site-relative double -> float): " + n + " configurations, |dS| mean " + (sum / n).ToString("E2") +
                              ", max " + worst.ToString("E2") + ", over 5e-5: " + over);
            Console.WriteLine("study twin (box minus site in float, absolute magnitudes ~1e4 m): |dS| max " + worstAbs.ToString("E2") +
                              " (w < 5 m: " + worstAbsSmallW.ToString("E2") + "), over 5e-5: " + overAbs);
            Assert.AreEqual(3000, n);
            Assert.IsTrue(worst <= 5e-5, "twin off by " + worst);
        }

        // Furnace (M2): omega0 = omega_media = 1, J = 1 everywhere: L + T = 1 on broken fields (random c, k, r, q, Delta), with and without
        // media; float round-off only.
        [TestMethod]
        public void StudyFurnaceHoldsOnBrokenFields()
        {
            foreach (bool withMedia in new[] { false, true })
            {
                var rng = new Random(4500 + (withMedia ? 1 : 0));
                double worst = 0;
                for (int ray = 0; ray < 2000; ray++)
                {
                    StudyState s = StudyState.Start();
                    int n = 5 + rng.Next(200);
                    for (int i = 0; i < n; i++)
                    {
                        double u = rng.NextDouble();
                        float c = u < 0.3 ? 0f : (u < 0.4 ? 1f : U(rng, 0, 1));
                        float q = rng.NextDouble() < 0.3 ? 1f : U(rng, 0, 1);
                        Step(ref s, c, U(rng, 0, 0.5), rng.NextDouble() < 0.5 ? 0f : U(rng, 0, 2), q, U(rng, 0.25, 80), 1f,
                            MarchRgb.Grey(1f), RandomMedia(rng, withMedia && rng.NextDouble() < 0.5, true), out _, out _);
                        double err = Math.Abs(s.L.R + s.T() - 1.0);
                        if (err > worst)
                            worst = err;
                        Assert.IsTrue(s.C >= 0f && s.C <= 1f && s.A >= 0f && s.A <= s.C + 1e-6f, "populations in range: C " + s.C + " A " + s.A);
                    }
                }
                Console.WriteLine("study furnace" + (withMedia ? " with media" : " no media") + ": max |L + T - 1| = " + worst.ToString("E2"));
                Assert.IsTrue(worst < 2e-5, "furnace off by " + worst);
            }
        }
    }
}
