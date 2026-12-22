using System;
using ReDefinition.Atmospheres.Skeleton;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE FLOAT TWIN OF THE GPU SKELETON (RdfSkeleton.cginc SkelEval has these operations in this order, in float). It reads the packed
    // slots (RdfPack) and gives ONE moisture level's wind, w and |zeta|, i.e. Skeleton.Sample restricted to what the trajectory needs:
    // the balanced flow at wind levels 1-3 (+ climatological wind + TC vortex), the w terms of level m (cyclone slabs without the warp-tier
    // spiral, belts, migratory highs, TC, MCS, Ekman, orography). Its purpose: test the packing and the transcription on the CPU against
    // the double skeleton BEFORE a GPU run (the GPU only confirms; S0-PLAN 3 "code review before every GPU run").
    // Frame distances use c = atan2(sin c, cos c) instead of acos (float acos loses 200 m near a centre); everything else follows Skeleton.
    // S: the body's dynamics reference table (D-MOD-1 G1; the GPU reads the same values as float from _RdfDyn, (float)S.X here).
    internal static class PackedSkeleton
    {
        internal delegate float SurfaceFn(float latRad, float lonRad);

        private static float Window(float b, float t, float z)
        {
            return Fm.SmoothStep(b - 0.15f, b, z) * (1f - Fm.SmoothStep(t, t + 0.15f, z));
        }

        private static void Slab(ref float asc, float a, float b, float t, float zm)
        {
            if (!(a > 0f)) return;
            float v = a * Window(b, t, zm);
            if (v > asc) asc = v;
        }

        // the compensation's shape of one template (CycloneTemplates.CompShape, GENERATOR-DESIGN 5.1 (C)): the max of the cold-sector and the
        // dry slot's geometry, faded over 3-4 L
        private static float CompShape(float x, float y, float rho, float n, float L, float wc, float dsAx, float dsAy, float hs, float minW)
        {
            if (!(rho < 4f * L)) return 0f;
            float v = Fm.SmoothStep(-2f * wc, -6f * wc, n) * Fm.Exp(-(rho * rho) / (4f * L * L));
            float al = (x * dsAx + y * dsAy) / L;
            if (al > 0f && al < 1.1f)
            {
                float perpM = Fm.Abs(-x * dsAy + y * dsAx - 0.3f * hs * al * al * L);
                float hwM = (0.08f + 0.3f * Fm.Sqrt(al)) * L, eD = Fm.Max(0.5f * hwM, 2f * minW);
                float eA = Fm.Max(0.2f, 2f * minW / L);
                v = Fm.Max(v, (1f - Fm.SmoothStep(hwM - eD, hwM, perpM)) * Fm.SmoothStep(0f, eA, al) * (1f - Fm.SmoothStep(1.1f - eA, 1.1f, al)));
            }
            return v * (1f - Fm.SmoothStep(3f * L, 4f * L, rho));
        }

        internal static float LogSpiral(float r, float psi, float rh, float k, float phi0, float phiMax, float minW)
        {
            if (phiMax <= 0f || r <= 0f) return 0f;
            float best = 0f;
            float phiBase = psi - phi0;
            phiBase -= Fm.TwoPi * Fm.Floor(phiBase / Fm.TwoPi);
            for (int n = 0; n < 3; n++)
            {
                float phi = phiBase + n * Fm.TwoPi;
                if (phi > phiMax) break;
                float rr = rh * Fm.Exp(-k * phi);
                float w = 0.25f * rr + 0.5f * minW;
                float dr = (r - rr) / w;
                float v = Fm.Exp(-dr * dr) * (1f - Fm.SmoothStep(phiMax - Fm.Pi, phiMax, phi)) * Fm.SmoothStep(0f, 0.5f, phi);
                if (v > best) best = v;
            }
            return best;
        }

        // the climatological steering (ClimatologicalSteering.AtLatitude) from the body constants
        internal static void Steering(float[] B, DynamicsReferenceTable S, float lat, out float east, out float north)
        {
            float la = Fm.Abs(lat), d = la / Fm.Deg;
            float wm = Fm.SmoothStep((float)S.RigidBandLoDeg, (float)S.RigidBandHiDeg, d);
            float wt = 1f - wm;
            east = B[18] * B[0] * Fm.Cos(lat) * wm - B[19] * wt;
            float pole = 1f - Fm.SmoothStep((float)S.PolarFadeLoDeg, (float)S.PolarFadeHiDeg, d);
            float v = B[20] * wm * pole + B[21] * wt * Fm.SmoothStep(0f, 5f, d);
            north = lat < 0f ? -v : v;
        }

        // a centre moved on the sphere by (east, north) m/s over dt s (Sphere.Move in float)
        internal static void MoveCentre(float R, ref float lat, ref float lon, float east, float north, float dt)
        {
            float cl = Fm.Cos(lat), sl = Fm.Sin(lat), co = Fm.Cos(lon), so = Fm.Sin(lon);
            float px = cl * co, py = cl * so, pz = sl;
            float tx = -so * east - sl * co * north, ty = co * east - sl * so * north, tz = cl * north;
            float sp = Fm.Sqrt(tx * tx + ty * ty + tz * tz);
            if (sp == 0f || dt == 0f) return;
            float a = sp * dt / R, ca = Fm.Cos(a), sa = Fm.Sin(a);
            float qx = px * ca + tx / sp * sa, qy = py * ca + ty / sp * sa, qz = pz * ca + tz / sp * sa;
            float ql = Fm.Sqrt(qx * qx + qy * qy + qz * qz);
            qx /= ql;
            qy /= ql;
            qz /= ql;
            lat = Fm.Atan2(qz, Fm.Sqrt(qx * qx + qy * qy));
            lon = Fm.Atan2(qy, qx);
        }

        // a centre unit vector moved by the steering at its latitude over dt s (P16 frame)
        internal static void MoveVec(float[] B, DynamicsReferenceTable S, ref float cx, ref float cy, ref float cz, float dt)
        {
            float lat = Fm.Atan2(cz, Fm.Sqrt(cx * cx + cy * cy)), se, sn;
            Steering(B, S, lat, out se, out sn);
            float rc = Fm.Sqrt(cx * cx + cy * cy);
            float ex = rc > 1e-7f ? -cy / rc : 0f, ey = rc > 1e-7f ? cx / rc : 1f;
            float nx = -cz * ey, ny = cz * ex, nz = cx * ey - cy * ex;
            float tx = ex * se + nx * sn, ty = ey * se + ny * sn, tz = nz * sn;
            float sp = Fm.Sqrt(tx * tx + ty * ty + tz * tz);
            if (sp == 0f || dt == 0f) return;
            float a = sp * dt / B[0], ca = Fm.Cos(a), sa = Fm.Sin(a);
            float qx = cx * ca + tx / sp * sa, qy = cy * ca + ty / sp * sa, qz = cz * ca + tz / sp * sa;
            float ql = Fm.Sqrt(qx * qx + qy * qy + qz * qz);
            cx = qx / ql;
            cy = qy / ql;
            cz = qz / ql;
        }

        // SYSTEM-RELATIVE GEOMETRY from unit vectors (P19 round 2; replaces the lat/lon differences): the place p seen from the centre c:
        // cos c, the distance rho (atan2(sin c, cos c) R), the bearing b of p at c (clockwise from north) and gamma, the bearing at p of the
        // great circle running away from c
        internal static void FrameVec(float px, float py, float pz, float cx, float cy, float cz, float R, out float cosC, out float rho, out float b,
            out float gamma)
        {
            cosC = px * cx + py * cy + pz * cz;
            float rc = Fm.Sqrt(cx * cx + cy * cy);
            float ecx = rc > 1e-7f ? -cy / rc : 0f, ecy = rc > 1e-7f ? cx / rc : 1f;
            float ncx = -cz * ecy, ncy = cz * ecx, ncz = cx * ecy - cy * ecx;
            float tx = px - cx * cosC, ty = py - cy * cosC, tz = pz - cz * cosC;
            float sinC = Fm.Sqrt(tx * tx + ty * ty + tz * tz);
            rho = Fm.Atan2(sinC, cosC) * R;
            b = Fm.Atan2(tx * ecx + ty * ecy, tx * ncx + ty * ncy + tz * ncz);
            float ux = px * cosC - cx, uy = py * cosC - cy, uz = pz * cosC - cz;
            float rp = Fm.Sqrt(px * px + py * py);
            float epx = rp > 1e-7f ? -py / rp : 0f, epy = rp > 1e-7f ? px / rp : 1f;
            float npx = -pz * epy, npy = pz * epx, npz = px * epy - py * epx;
            gamma = Fm.Atan2(ux * epx + uy * epy, ux * npx + uy * npy + uz * npz);
        }

        // the compact C1 Gaussian (CycloneTemplates.CompactGauss)
        internal static void CompactGauss(float e, float ec, out float g, out float g1, out float g2)
        {
            if (e >= ec)
            {
                g = g1 = g2 = 0f;
                return;
            }
            float ex = Fm.Exp(-e), ee = Fm.Exp(-ec);
            g = ex - ee * (1f + ec - e);
            g1 = ee - ex;
            g2 = ex;
        }

        // rhoA: (float) of the table's AirDensityE (the GPU's SR_AirDensityE)
        internal static float Holland(float rE, float rmwE, float b, float dp, float fAbs, float rhoA)
        {
            if (!(rE > 1f)) return 0f;
            float q = Fm.Pow(rmwE / rE, b);
            float a = b * dp / rhoA * q * Fm.Exp(-q);
            float h = 0.5f * rE * fAbs;
            float v = Fm.Sqrt(a + h * h) - h;
            return v > 0f ? v : 0f;
        }

        // THE CLIMATOLOGICAL WIND ROWS in float (ClimateWindRows.At; RdfSkeleton.cginc RdfClimateWind, same operations): Wr = the body's
        // ClimateWindRows.GpuPack(), dd |latitude| (deg), jetDeg the season's jet, jetA the annual jet (the rows' axis); east and POLEWARD
        // (reference m/s) at level k
        internal static void ClimateWind(float[] Wr, float jetA, float dd, float jetDeg, int k, out float east, out float pole)
        {
            float a = dd <= jetDeg ? dd * (jetA / jetDeg) : jetA + (dd - jetDeg) * ((90f - jetA) / (90f - jetDeg));
            float x = a * ClimateWindRows.InvStepF;
            int i = (int)x;
            if (i > ClimateWindRows.Rows - 2) i = ClimateWindRows.Rows - 2;
            float f = x - i;
            float e0 = Wr[12 * i + k], e1 = Wr[12 * i + 12 + k], p0 = Wr[12 * i + 4 + k], p1 = Wr[12 * i + 16 + k];
            east = e0 + (e1 - e0) * f;
            pole = p0 + (p1 - p0) * f;
        }

        // One level's wind (body m/s), w (body m/s) and |zeta| (body 1/s) at (lat, lon) from slot o (float offset) of S; shift: the stage's UT
        // minus the slot's UT (s): every tracked system (templates, migratory highs, TCs, MCS) moves by the steering over it (P19 choice C2).
        // Wr: the body's climatological wind rows (ClimateWindRows.GpuPack, the GPU's _RdfWind).
        internal static void Eval(float[] Sl, int o, float[] B, DynamicsReferenceTable S, float[] Wr, float lat, float lon, int m, float shift,
            SurfaceFn water, SurfaceFn heff, out float east, out float north, out float w, out float zetaAbs)
        {
            Eval(Sl, o, B, S, Wr, Fm.Cos(lat) * Fm.Cos(lon), Fm.Cos(lat) * Fm.Sin(lon), Fm.Sin(lat), lat, lon, m, shift, water, heff, out east, out north,
                out w, out zetaAbs);
        }

        // px, py, pz: the place as a unit vector (P16 frame; the GPU passes the trajectory's own vector), lat / lon the same place
        internal static void Eval(float[] Sl, int o, float[] B, DynamicsReferenceTable S, float[] Wr, float px, float py, float pz, float lat, float lon,
            int m, float shift, SurfaceFn water, SurfaceFn heff, out float east, out float north, out float w, out float zetaAbs)
        {
            float R = B[0], Sh = B[1], Sv = B[2], St = B[3], SF = B[4], WF = B[5], minW = B[6], minWL2 = B[7], texelM = B[8], highAx = B[9];
            float omegaE = B[10];
            int flags = (int)B[11];
            float zm = m == 0 ? B[22] : (m == 1 ? B[23] : B[24]);
            float sinLat = Fm.Sin(lat), cosLat = Fm.Cos(lat);
            float declLag = Sl[o + 0];
            int nT = (int)Sl[o + 1], nH = (int)Sl[o + 2], nC = (int)Sl[o + 3], nM = (int)Sl[o + 4];
            int ph = o + 8;

            // ---- belts (Belts.At)
            float itczLat = (float)S.ItczSeasonFactor * declLag;
            float la = Fm.Abs(lat);
            float moist = water(lat, lon);
            float beltLat = lat - itczLat;
            float beltW2 = (float)S.BeltWidth2, subOff = 0f, subW2 = (float)S.SubWidth2;
            if (Fm.Abs(beltLat) < 0.9f)
            {
                // GEN-1 item 4: the 3-degree meander and the 0.8-1.25 width modulation (Belts.At)
                float mer = 0.0198f * Fm.Sin(lon + Sl[ph + 0]) + 0.0148f * Fm.Sin(2f * lon + Sl[ph + 1]) + 0.0105f * Fm.Sin(3f * lon + Sl[ph + 2])
                            + 0.0073f * Fm.Sin(4f * lon + Sl[ph + 3]);
                beltLat -= mer + 0.9f * itczLat * (1f - moist);
                float wmv = Fm.Clamp(1f + 0.154f * Fm.Sin(3f * lon + Sl[ph + 11]) + 0.096f * Fm.Sin(5f * lon + Sl[ph + 4]), 0.8f, 1.25f);
                beltW2 = (float)S.BeltWidth2 * wmv * wmv;
            }
            else beltLat = 9f;
            if (la < 1.3f)
            {
                subOff = 0.08f * Fm.Sin(2f * lon + Sl[ph + 8]) + 0.06f * Fm.Sin(3f * lon + Sl[ph + 9]) + 0.04f * Fm.Sin(5f * lon + Sl[ph + 10]);
                subW2 = (float)S.SubWidth2 * (1f + 0.357142857f * Fm.Sin(4f * lon + Sl[ph + 12]));
            }
            float belt = Fm.Exp(-(beltLat * beltLat) / beltW2);
            float e1 = (float)S.SubtropicalLatDeg * Fm.Deg + subOff;
            float sub = Fm.Exp(-((la - e1) * (la - e1)) / subW2);
            {
                float ax = highAx, ay = 0.45f * ax, sum = 0f;
                for (int hemi = 0; hemi < 2; hemi++)
                {
                    float hsH = hemi == 0 ? 1f : -1f;
                    float latH = hsH * ((float)S.SubtropicalLatDeg * Fm.Deg + (float)S.BeltSeasonFactor * hsH * declLag);
                    for (int k = 0; k < 3; k++)
                    {
                        float dx = Fm.WrapPi(lon - B[12 + hemi * 3 + k]) * R * cosLat - 0.3f * ax;
                        float dy = (lat - latH) * R;
                        float e = dx * dx / (ax * ax) + dy * dy / (ay * ay);
                        if (e < 9f) sum += Fm.Exp(-e);
                    }
                }
                sub = Fm.Max(0.4f * sub, Fm.Min(1f, sum));
            }

            // ---- cyclone templates: level m's slabs and descent; the pressure gradient at wind levels 1-3 and the level-1 Laplacian; the band's
            // own slab and the warm-conveyor masks (GEN-1 item 1, Skeleton.Sample)
            float asc = 0f, desc = 0f, envSum = 0f, bandA = 0f, ms = 0f, tComp = 0f;
            float ge1 = 0f, gn1 = 0f, ge2 = 0f, gn2 = 0f, ge3 = 0f, gn3 = 0f, lap1 = 0f;
            for (int i = 0; i < nT; i++)
            {
                int p = o + (RdfPackLayout.TemplateBase + i * RdfPackLayout.TemplateStride) * 4;
                float tcx = Sl[p + 0], tcy = Sl[p + 1], tcz = Sl[p + 2], rot = Sl[p + 3], L = Sl[p + 4], hs = Sl[p + 5];
                // the triple point moved by the steering (SkeletonRdfField.ShiftTracked)
                if (shift != 0f) MoveVec(B, S, ref tcx, ref tcy, ref tcz, shift);
                int fl = (int)Sl[p + 6];
                bool sk = (fl & 1) != 0, headOnly = (fl & 2) != 0;
                // frame (azimuthal equidistant about T) from the unit vectors
                float cosC, rho, bb, gamma;
                FrameVec(px, py, pz, tcx, tcy, tcz, R, out cosC, out rho, out bb, out gamma);
                if (cosC < Sl[p + 7] || rho > Sl[p + 8]) continue;
                float bm = hs > 0f ? bb : Fm.Pi - bb;
                float bf = bm + rot;
                float sbf = Fm.Sin(bf), cbf = Fm.Cos(bf);
                float x = rho * sbf, y = rho * cbf;
                float GM = Sl[p + 9], GO = Sl[p + 10], GD = Sl[p + 11], GF = Sl[p + 12], GB = Sl[p + 13], GS = Sl[p + 14];
                float amp = Sl[p + 15], pAmp = Sl[p + 16], wWin = Sl[p + 18], clipLat = Sl[p + 19];
                float sTc = Sl[p + 20], cTc = Sl[p + 21], kappa = Sl[p + 22], lc = Sl[p + 23], wc = Sl[p + 24];
                float sTw = Sl[p + 25], cTw = Sl[p + 26], ds = Sl[p + 27], cc = Sl[p + 28], x0 = Sl[p + 29], lw = Sl[p + 30];
                float cx = Sl[p + 31], cy = Sl[p + 32], rh = Sl[p + 33], dsAx = Sl[p + 34], dsAy = Sl[p + 35], omg = Sl[p + 36];
                float envAmp = Sl[p + 38], envRing = Sl[p + 39];

                float fade = 1f - GD;
                float clip = Fm.SmoothStep(clipLat - 0.1745f, clipLat, hs * lat);
                float frontsOn = headOnly ? 0f : fade * clip;
                // cold-front band
                float along = x * -sTc + y * -cTc;
                float n = x * cTc + y * -sTc - kappa * along * along;
                if (frontsOn > 0f && along > -wc && along < lc + wc)
                {
                    float eL = Fm.Max(0.25f * wc, minW), eT = Fm.Max(0.5f * wc, minW);
                    float prof = n >= 0f ? 1f - Fm.SmoothStep(0.25f * wc, 0.25f * wc + eL, n) : 1f - Fm.SmoothStep(0.5f * wc, 0.5f * wc + eT, -n);
                    float taper = Fm.SmoothStep(-0.05f * lc, 0.15f * lc, along) * (1f - Fm.SmoothStep(0.85f * lc, lc, along));
                    float fracture = 1f;
                    if (sk && GF > 0f)
                    {
                        float fa = along / (0.6f * L);
                        fracture = 1f - 0.9f * GF * Fm.Exp(-fa * fa);
                    }
                    float band = prof * taper * frontsOn * fracture;
                    if (band > 0f)
                    {
                        float tBand = 1f - 0.6f * Fm.Clamp(along / lc, 0f, 1f);
                        // the high level's top floored (GENERATOR-DESIGN 5.1 (F), CycloneTemplates.HighBandTop)
                        if (m == 2) tBand = Fm.Max(tBand, (float)CycloneTemplates.HighBandTopFloor);
                        Slab(ref asc, amp * band, 0.05f, tBand, zm);
                        Slab(ref bandA, amp * band, 0.05f, tBand, zm);
                    }
                }
                // warm-front shield
                float xw = x * sTw + y * cTw, d = x * -cTw + y * sTw;
                float dc = d - 0.25f * (xw - 0.45f * lw) * (xw - 0.45f * lw) / L;
                if (frontsOn > 0f && xw > -0.35f * L && xw < lw + 0.2f * L && d > -(0.35f * ds + 2f * minW))
                {
                    float q = (xw - x0) / lw;
                    float edge = ds * (1f + cc * (1f - q * q));
                    float ax0 = (xw - 0.45f * lw) / (0.62f * lw);
                    edge *= 1f - 0.45f * Fm.Min(1f, ax0 * ax0);
                    if (edge < 0.3f * ds) edge = 0.3f * ds;
                    float rel = d / edge, relRim = dc / edge;
                    float e = minW / edge;
                    float hwA = 0.62f * lw * (1f - 0.45f * rel * rel);
                    float axw = (xw - 0.45f * lw) / hwA;
                    float taper = axw < 0f ? 1f - Fm.SmoothStep(0.35f, 1f, -axw) : 1f - Fm.SmoothStep(0.15f, 1f, axw);
                    float eRim = Fm.Max(0.2f, e);
                    float a = amp * Fm.SmoothStep(0.02f - eRim, 0.02f, relRim) * (1f - Fm.SmoothStep(1f - e, 1f, rel)) * taper * frontsOn;
                    if (a > 0f) Slab(ref asc, a, 0.75f * Fm.Clamp(rel, 0f, 1f), 1f, zm);
                }
                // head
                float hx = x - cx, hy = y - cy;
                float hr = Fm.Sqrt(hx * hx + hy * hy);
                float headOn = headOnly ? 1f : (GM + GO + GD);
                if (headOn > 0f && hr < rh + 3f * (0.25f * rh + minW))
                {
                    float g = hr / (0.6f * rh);
                    float head = Fm.Exp(-g * g) * headOn;
                    if (head > 1e-4f) Slab(ref asc, amp * head, 0.05f, 1f, zm);
                }
                // Shapiro-Keyser bent-back front and seclusion
                if (sk && (GB > 0f || GS > 0f))
                {
                    float rb = 0.7f * rh, wb = Fm.Max(0.12f * L, minW);
                    float dr = (hr - rb) / wb;
                    if (dr * dr < 16f)
                    {
                        float start = Fm.Atan2(-cy, -cx);
                        float ext = Fm.Min(Fm.TwoPi, GB * 1.5f * Fm.Pi + GS * 0.5f * Fm.Pi);
                        float phi = Fm.Atan2(hy, hx) - start;
                        phi -= Fm.TwoPi * Fm.Floor(phi / Fm.TwoPi);
                        float arc = Fm.SmoothStep(0f, 0.3f, phi) * (1f - Fm.SmoothStep(ext - 0.5f, ext, phi));
                        float a = 0.8f * amp * Fm.Exp(-dr * dr) * arc * fade;
                        if (a > 0f) Slab(ref asc, a, 0.05f, 0.8f, zm);
                    }
                    if (GS > 0f)
                    {
                        float core = 1f - Fm.SmoothStep(0.25f * rb, 0.5f * rb, hr);
                        desc = Fm.Max(desc, 0.6f * GS * core);
                    }
                }
                // broad weak ascent, summed (CycloneTemplates.Evaluate / SetEnvelope, D-P18-2): level 0 the pair with zero integral on the
                // sphere, the mid / high levels the core alone (its ascent returns through the template's own compensation, GENERATOR-DESIGN 5.1 (C))
                if (envAmp > 0f)
                {
                    float ea = (float)S.EnvelopeCoreL * L, eb = (float)S.EnvelopeRingL * L, r2 = rho * rho;
                    float dog = Fm.Exp(-r2 / (ea * ea));
                    if (m == 0) dog -= envRing * Fm.Exp(-r2 / (eb * eb));
                    envSum += envAmp * dog * (1f - Fm.SmoothStep(3f * L, 4f * L, rho)) * Window(0.05f, 0.7f, zm);
                }
                // the template's own compensating descent (CycloneTemplates.SetCompensation / CompShape, GENERATOR-DESIGN 5.1 (C)), mid / high only
                if (m > 0)
                {
                    float ck = Sl[p + RdfPackLayout.CompFloat + (m == 1 ? 0 : 1)];
                    if (ck > 0f) tComp += ck * CompShape(x, y, rho, n, L, wc, dsAx, dsAy, hs, minW);
                }
                // dry slot
                if (!headOnly && (GM + GO + GD) > 0f)
                {
                    float al = (x * dsAx + y * dsAy) / L;
                    if (al > 0f && al < 1.1f)
                    {
                        float perpM = Fm.Abs(-x * dsAy + y * dsAx - 0.3f * hs * al * al * L);
                        float hwM = (0.08f + 0.3f * Fm.Sqrt(al)) * L, eD = Fm.Max(0.5f * hwM, 2f * minW);
                        float eA = Fm.Max(0.2f, 2f * minW / L);
                        float dsv = (1f - Fm.SmoothStep(hwM - eD, hwM, perpM)) * Fm.SmoothStep(0f, eA, al) * (1f - Fm.SmoothStep(1.1f - eA, 1.1f, al))
                                    * (GM + GO + GD) * 0.95f;
                        desc = Fm.Max(desc, dsv);
                    }
                }
                // warm sector
                float env15 = Fm.Exp(-(rho * rho) / (2.25f * L * L));
                float ws = headOnly ? 0f : Fm.SmoothStep(0f, wc, n) * Fm.SmoothStep(0f, Fm.Max(0.35f * ds, 3f * minW), -dc) * env15 * fade;
                if (ws > 0f) Slab(ref asc, 0.3f * omg * ws, 0f, 0.12f, zm);
                // the warm-conveyor mask (CycloneTemplates.WcbMask)
                if (!headOnly)
                {
                    float cullRho = Sl[p + 8];
                    float pm = (1f - Fm.SmoothStep((float)CycloneTemplates.WcbPlateauInL * L, (float)CycloneTemplates.WcbPlateauOutL * L, rho))
                               * (1f - Fm.SmoothStep((float)CycloneTemplates.WcbCullTaper * cullRho, cullRho, rho)) * fade;
                    if (pm > 0f)
                    {
                        float swm = Fm.SmoothStep(0f, Fm.Max(0.35f * ds, 3f * minW), -dc);
                        if (swm > 0f)
                        {
                            float eTm = Fm.Max(0.5f * wc, minW);
                            ms = Fm.Max(ms, Fm.SmoothStep(-0.5f * wc - eTm, 0f, n) * swm * pm);
                        }
                    }
                }

                // pressure bumps at levels 1 (untilted), 2 (0.15 L west), 3 (0.3 L west), amplitudes 1 / 0.9 / 0.7
                for (int k = 1; k < 4; k++)
                {
                    float xs = x + (float)S.CycloneLevelTilt(k) * L;
                    float gx = 0f, gy = 0f, lap = 0f, pt = 0f, gxt = 0f, gyt = 0f, lapt = 0f;
                    Bump(xs, y, cx, cy, 0.6f * L, -pAmp, ref gx, ref gy, ref lap);
                    if (!headOnly)
                    {
                        Bump(xs, y, 1.6f * L, 0f, 0.8f * L, 0.6f * pAmp, ref gx, ref gy, ref lap);
                        float bx = 0.5f * lc * -sTc - 0.8f * L * cTc, by = 0.5f * lc * -cTc - 0.8f * L * -sTc;
                        if (B[28] > 0f) Bump(xs, y, bx, by, 0.6f * L, 0.4f * pAmp * B[28], ref gx, ref gy, ref lap);
                        LineTrough(xs, y, sTc, cTc, kappa, lc, wc, (float)CycloneTemplates.LineTroughPAmp * pAmp * fade, ref pt, ref gxt, ref gyt, ref lapt);
                    }
                    float dpdE, dpdN, dtE, dtN;
                    FrameToEastNorth(rho, sbf, cbf, hs, R, gamma, gx, gy, out dpdE, out dpdN);
                    FrameToEastNorth(rho, sbf, cbf, hs, R, gamma, gxt, gyt, out dtE, out dtN);
                    // the trough under the fronts' clip with the product rule (CycloneTemplates.AddClipped, D-GF-134)
                    {
                        float c1, c2;
                        float cl = SmoothD(clipLat - 0.1745f, clipLat, hs * lat, out c1, out c2);
                        float cyN = hs * c1 / R, clap = (c2 - sinLat / cosLat * hs * c1) / (R * R);
                        dpdE += cl * dtE;
                        dpdN += cl * dtN + pt * cyN;
                        lap += cl * lapt + 2f * cyN * dtN + pt * clap;
                    }
                    float f = (float)S.CycloneLevelAmp(k);
                    if (k == 1) { ge1 += f * dpdE; gn1 += f * dpdN; lap1 += lap; }
                    else if (k == 2) { ge2 += f * dpdE; gn2 += f * dpdN; }
                    else { ge3 += f * dpdE; gn3 += f * dpdN; }
                }
            }
            // the meridional cells (Skeleton.CellWeights) for the subtropical renormalisation and the mass balance
            float hc = (float)S.BalanceCellBlendDeg * Fm.Deg, shc = (float)S.BeltSeasonFactor * declLag;
            float scl = (float)S.SubtropicalLatDeg * Fm.Deg, itc = (float)S.ItczSeasonFactor * declLag;
            float s0 = Fm.SmoothStep(-scl + shc - hc, -scl + shc + hc, lat), s1 = Fm.SmoothStep(itc - hc, itc + hc, lat);
            float s2 = Fm.SmoothStep(scl + shc - hc, scl + shc + hc, lat);
            // rev 7b: the mask acts only in the extratropical cells (Skeleton.Sample: M_s x (c0 + c3))
            ms *= (1f - s0) + s2;
            float wFront, wBelt;
            if (m == 0)
            {
                wFront = (float)S.WFrontE * (asc + envSum) - (float)S.WDryE * desc;
                wBelt = (float)S.WBeltE * belt - 0.5f * (float)S.WSubE * sub;
            }
            else
            {
                // GEN-1 item 1 (Skeleton.Sample): the band at WBandE, the dry slot, the templates' own compensation and the subtropical
                // subsidence x (1 - M_s), the latter renormalised per cell (R_j, header floats 36-39)
                int rb = o + RdfPackLayout.SubRFloat;
                float subR = Sl[rb] * (1f - s0) + Sl[rb + 1] * (s0 - s1) + Sl[rb + 2] * (s1 - s2) + Sl[rb + 3] * s2;
                wFront = Fm.Max((float)S.WFrontE * asc, (float)S.WBandE * bandA) + (float)S.WFrontE * envSum - ((float)S.WDryE * desc + tComp) * (1f - ms);
                wBelt = (float)S.WBeltE * belt - (float)S.WSubE * sub * (1f - ms) * (1f + subR);
            }

            // ---- anticyclones
            float wHigh = 0f;
            for (int i = 0; i < nH; i++)
            {
                int p = o + (RdfPackLayout.HighBase + i * RdfPackLayout.HighStride) * 4;
                float hLat = Sl[p + 0], hLon = Sl[p + 1];
                if (shift != 0f && Sl[p + 5] > 0.5f)
                {
                    float se, sn;
                    Steering(B, S, hLat, out se, out sn);
                    MoveCentre(R, ref hLat, ref hLon, se, sn, shift);
                }
                float dx = Fm.WrapPi(lon - hLon) * R * cosLat, dy = (lat - hLat) * R;
                float ax2 = Sl[p + 2] * Sl[p + 2], ay2 = Sl[p + 3] * Sl[p + 3];
                float e = dx * dx / ax2 + dy * dy / ay2;
                if (e >= (float)Skeleton.Skeleton.HighCut) continue;
                float wgt, g1, g2;
                CompactGauss(e, (float)Skeleton.Skeleton.HighCut, out wgt, out g1, out g2);
                float hamp = Sl[p + 4];
                float he = hamp * g1 * 2f * dx / ax2, hn = hamp * g1 * 2f * dy / ay2;
                lap1 += hamp * (g2 * (4f * dx * dx / (ax2 * ax2) + 4f * dy * dy / (ay2 * ay2)) + g1 * (2f / ax2 + 2f / ay2));
                ge1 += he;
                gn1 += hn;
                ge2 += (float)S.HighLevelAmp(2) * he;
                gn2 += (float)S.HighLevelAmp(2) * hn;
                ge3 += (float)S.HighLevelAmp(3) * he;
                gn3 += (float)S.HighLevelAmp(3) * hn;
                if (Sl[p + 5] > 0.5f)
                {
                    if (m == 0) wHigh -= 0.5f * (float)S.WHighE * Sl[p + 6] * wgt;
                    else wHigh -= (float)S.WHighE * Sl[p + 6] * wgt * (1f - ms) * (1f + Sl[p + 7]);
                }
            }

            // ---- tropical cyclones
            float wTc = 0f, zetaTc = 0f;
            float te1 = 0f, tn1 = 0f, te2 = 0f, tn2 = 0f, te3 = 0f, tn3 = 0f;
            for (int i = 0; i < nC; i++)
            {
                int p = o + (RdfPackLayout.TcBase + i * RdfPackLayout.TcStride) * 4;
                float ccx = Sl[p + 0], ccy = Sl[p + 1], ccz = Sl[p + 2];
                if (shift != 0f) MoveVec(B, S, ref ccx, ref ccy, ref ccz, shift);
                float hsC = Sl[p + 4], rmwE = Sl[p + 5], dp = Sl[p + 6], bH = Sl[p + 7], win = Sl[p + 8];
                int bands = (int)Sl[p + 9];
                float kS = Sl[p + 10], phi0 = Sl[p + 11], outer = Sl[p + 12], rmwM = Sl[p + 13], reach = Sl[p + 14], fAbs = Sl[p + 15];
                float cosC, r, bearing, gamma;
                FrameVec(px, py, pz, ccx, ccy, ccz, R, out cosC, out r, out bearing, out gamma);
                if (cosC < Fm.Cos(Fm.Min(Fm.Pi, reach / R))) continue;
                // the reach taper (TropicalCyclones.ReachTaper) on w, wind and vorticity
                float taper = 1f - Fm.SmoothStep((1f - (float)S.TcPressureTaper) * reach, reach, r);
                win *= taper;
                float rn = r / rmwM;
                float ew = (rn - 1f) / (float)S.TcEyewallWidth;
                float eyewall = (float)S.WTcEyewallE * Fm.Exp(-ew * ew);
                float eye = (float)S.WTcEyeE * (1f - Fm.SmoothStep((float)S.TcEyeIn, (float)S.TcEyeOut, rn));
                // band forcing
                float psi = Fm.HalfPi - bearing;
                if (hsC < 0f) psi = -psi;
                float band = 0f;
                for (int k = 0; k < bands; k++)
                {
                    float ampB = k == 0 ? 1f : (float)S.TcSecondaryBandAmp;
                    float v = LogSpiral(r, psi, outer, kS, phi0 + Fm.TwoPi * k / bands, (float)S.TcBandTurns * Fm.Pi, minWL2) * ampB;
                    if (v > band) band = v;
                }
                band *= Fm.SmoothStep((float)S.TcBandStartLo, (float)S.TcBandStartHi, r / rmwM);
                float bandW = (float)S.WTcBandE * band;
                wTc += win * (eyewall + eye + (m == 2 ? (float)S.TcBandJetShare : 1f) * bandW);
                // wind
                float rE = r * Sh;
                float vBody = Holland(rE, rmwE, bH, dp, fAbs, (float)S.AirDensityE) * SF * taper;
                float sg = Fm.Sin(gamma), cg = Fm.Cos(gamma);
                float tE = -cg * hsC, tN = sg * hsC;
                float inflow = (float)S.TcInflowDeg * Fm.Deg, ci = Fm.Cos(inflow), si = Fm.Sin(inflow);
                te1 += (float)S.TcLevelFactor(1) * vBody * (ci * tE - si * sg);
                tn1 += (float)S.TcLevelFactor(1) * vBody * (ci * tN - si * cg);
                te2 += (float)S.TcLevelFactor(2) * vBody * tE;
                tn2 += (float)S.TcLevelFactor(2) * vBody * tN;
                te3 += (float)S.TcLevelFactor(3) * vBody * tE;
                tn3 += (float)S.TcLevelFactor(3) * vBody * tN;
                // vorticity (central difference of the Holland profile)
                float rv = rE > 100f ? rE : 100f;
                float hv = 0.01f * rv;
                float rhoT = (float)S.AirDensityE;
                float v0 = Holland(rv, rmwE, bH, dp, fAbs, rhoT);
                float dv = (Holland(rv + hv, rmwE, bH, dp, fAbs, rhoT) - Holland(rv - hv, rmwE, bH, dp, fAbs, rhoT)) / (2f * hv);
                zetaTc += (dv + v0 / rv) * hsC * win;
            }

            // ---- MCS and squall lines (max over systems)
            float mcs = 0f;
            for (int i = 0; i < nM; i++)
            {
                int p = o + (RdfPackLayout.McsBase + i * RdfPackLayout.McsStride) * 4;
                float mLat = Sl[p + 0], mLon = Sl[p + 1];
                if (shift != 0f)
                {
                    float se, sn;
                    Steering(B, S, mLat, out se, out sn);
                    MoveCentre(R, ref mLat, ref mLon, se, sn, shift);
                }
                float dx = Fm.WrapPi(lon - mLon) * R * cosLat, dy = (lat - mLat) * R;
                float ca = Sl[p + 2], sa = Sl[p + 3], asp = Sl[p + 4], rad = Sl[p + 5], st = Sl[p + 6];
                float reachM = (float)S.McsReach * rad * asp;
                if (dx * dx + dy * dy > reachM * reachM) continue;
                float invAlong = 1f / (rad * asp), invAcross = asp / rad;
                float mx = (dx * ca + dy * sa) * invAlong, my = (-dx * sa + dy * ca) * invAcross;
                float r2 = mx * mx + my * my;
                float v;
                if (m == 0)
                {
                    float r2L = r2;
                    if (Sl[p + 7] > 0.5f)
                    {
                        float dxL = dx - Sl[p + 8] * (float)S.SquallLeadShare * rad / asp;
                        float qx = (dxL * ca + dy * sa) * invAlong, qy = (-dxL * sa + dy * ca) * invAcross;
                        r2L = qx * qx + qy * qy;
                    }
                    v = st * Fm.Exp(-r2L);
                }
                else v = st * Fm.Exp(-r2 / (m == 1 ? 1.44f : 2.56f));
                if (v > mcs) mcs = v;
            }

            // ---- the balanced flow at wind levels 1-3 + climatological wind + TC
            float fCap = 2f * omegaE * Fm.Sin((float)S.CoriolisCapDeg * Fm.Deg);
            float f0 = 2f * omegaE * sinLat;
            float fe = f0 / (f0 * f0 + fCap * fCap);
            float rhoA = (float)S.AirDensityE, vsat = (float)(S.SaturationJetFactor * S.JetSpeedE);
            float hsP = lat < 0f ? -1f : 1f;
            float jetDeg = (float)S.JetLatDeg + (float)S.BeltSeasonFactor * hsP * declLag / Fm.Deg;
            float dd = la / Fm.Deg;
            float ce1, ce2, ce3, cp1, cp2, cp3;
            ClimateWind(Wr, (float)S.JetLatDeg, dd, jetDeg, 1, out ce1, out cp1);
            ClimateWind(Wr, (float)S.JetLatDeg, dd, jetDeg, 2, out ce2, out cp2);
            ClimateWind(Wr, (float)S.JetLatDeg, dd, jetDeg, 3, out ce3, out cp3);
            cp1 *= hsP;
            cp2 *= hsP;
            cp3 *= hsP;
            float w1e, w1n, w2e, w2n, w3e, w3n;
            Balanced(ge1, gn1, Sh, rhoA, fe, vsat, out w1e, out w1n);
            Balanced(ge2, gn2, Sh, rhoA, fe, vsat, out w2e, out w2n);
            Balanced(ge3, gn3, Sh, rhoA, fe, vsat, out w3e, out w3n);
            w1e = SF * ce1 + SF * w1e + te1;
            w1n = SF * cp1 + SF * w1n + tn1;
            w2e = SF * ce2 + SF * w2e + te2;
            w2n = SF * cp2 + SF * w2n + tn2;
            w3e = SF * ce3 + SF * w3e + te3;
            w3n = SF * cp3 + SF * w3n + tn3;
            if (m == 0) { east = w1e; north = w1n; }
            else if (m == 1)
            {
                float t = B[26];
                east = w2e + (w3e - w2e) * t;
                north = w2n + (w3n - w2n) * t;
            }
            else { east = w3e; north = w3n; }

            // ---- Ekman pumping at the BL top
            float fE = 2f * omegaE * sinLat;
            float af = Fm.Max(Fm.Abs(fE), fCap);
            float lapE = lap1 / (Sh * Sh);
            float ek = Fm.Sqrt((float)S.EkmanViscosityE / (2f * af));
            // the divergence form's dG/dy dp/dy (Skeleton.Sample, D-P18-2)
            float dfdy = Fm.Abs(fE) > fCap ? 2f * omegaE * cosLat * hsP / (R * Sh) : 0f;
            float flux = -1.5f / af * dfdy * gn1 / Sh;
            float wEk = WF * ek * ((lapE + flux) / (rhoA * af) + zetaTc * hsP);
            float zetaGeo = lapE / (rhoA * af);

            // ---- orographic lift at the BL top
            float wOro = 0f;
            if ((flags & 2) != 0 && m < 2)
            {
                // zero over sea; over land ramped in over one texel's height change (Skeleton.Sample, P21C merge check item 3)
                float h0 = heff(lat, lon);
                if (h0 > 0f)
                {
                    float dLon = texelM / (R * Fm.Max(cosLat, 1e-6f)), dLat = texelM / R;
                    float dhdx = (heff(lat, lon + dLon) - heff(lat, lon - dLon)) / (2f * texelM);
                    float dhdy = (heff(lat + dLat, lon) - heff(lat - dLat, lon)) / (2f * texelM);
                    // the level-1 wind (Skeleton.Sample; rev 7b: the orographic pair is out of the cell closure, so the D-GF-76 wind without
                    // the line trough is gone)
                    float uE = Fm.Sqrt(w1e * w1e + w1n * w1n) * Sh / St;
                    float fr = uE / ((float)S.BruntE * h0 * Sv);
                    float ramp = Fm.Min(1f, h0 / (Fm.Sqrt(dhdx * dhdx + dhdy * dhdy) * texelM));
                    wOro = ramp * Fm.Min(1f, fr) * (w1e * dhdx + w1n * dhdy);
                }
            }

            float share = m == 0 ? 1f : (m == 1 ? 0.5f : 0f);
            w = (wFront + wBelt + wHigh + wTc + mcs) * WF + share * (wEk + wOro);
            // the mass balance per meridional cell (Skeleton.Balance / CellWeights; header floats 24 + 4 m + j)
            {
                int cb = o + RdfPackLayout.BalanceFloat + RdfPackLayout.BalanceLevelFloats * m;
                float comp = Sl[cb] * (1f - s0) + Sl[cb + 1] * (s0 - s1) + Sl[cb + 2] * (s1 - s2) + Sl[cb + 3] * s2;
                // the cell-wide remainder by the raw w's descent weight alone (rev 7, Skeleton.Balance)
                w -= comp * (1f - Fm.SmoothStep(0f, (float)S.BalanceAscentE * WF, w));
            }
            zetaAbs = (Fm.Abs(zetaGeo) + Fm.Abs(zetaTc)) * St;
        }

        private static void Bump(float x, float y, float qx, float qy, float wd, float amp, ref float gx, ref float gy, ref float lap)
        {
            float dx = x - qx, dy = y - qy;
            float w2 = wd * wd;
            float e = (dx * dx + dy * dy) / w2;
            float g, g1, g2;
            CompactGauss(e, (float)CycloneTemplates.BumpCut, out g, out g1, out g2);
            if (g1 == 0f && g == 0f) return;
            gx += amp * g1 * 2f * dx / w2;
            gy += amp * g1 * 2f * dy / w2;
            lap += amp * (g2 * 4f * e / w2 + g1 * 4f / w2);
        }

        // smoothstep and its first two derivatives (CycloneTemplates.SmoothD)
        private static float SmoothD(float a, float b, float x, out float d1, out float d2)
        {
            float h = b - a, t = (x - a) / h;
            if (t <= 0f || t >= 1f)
            {
                d1 = d2 = 0f;
                return t <= 0f ? 0f : 1f;
            }
            d1 = 6f * t * (1f - t) / h;
            d2 = (6f - 12f * t) / (h * h);
            return t * t * (3f - 2f * t);
        }

        // the line trough on the cold-front band (CycloneTemplates.LineTrough, GEN-1 item 1): gradient and Laplacian
        private static void LineTrough(float xs, float y, float sTc, float cTc, float kappa, float lc, float wc, float amp, ref float p, ref float gx,
            ref float gy, ref float lap)
        {
            float dcx = -sTc, dcy = -cTc, ecx = cTc, ecy = -sTc;
            float a = xs * dcx + y * dcy;
            if (!(a > -0.05f * lc && a < lc)) return;
            float n = xs * ecx + y * ecy - kappa * a * a;
            float w2 = wc * wc;
            float e = n * n / w2;
            if (e >= (float)CycloneTemplates.BumpCut) return;
            float g, g1, g2;
            CompactGauss(e, (float)CycloneTemplates.BumpCut, out g, out g1, out g2);
            float s1d1, s1d2, s2d1, s2d2;
            float s1 = SmoothD(-0.05f * lc, 0.15f * lc, a, out s1d1, out s1d2);
            float s2 = SmoothD(0.85f * lc, lc, a, out s2d1, out s2d2);
            float tau = s1 * (1f - s2), tau1 = s1d1 * (1f - s2) - s1 * s2d1, tau2 = s1d2 * (1f - s2) - 2f * s1d1 * s2d1 - s1 * s2d2;
            float nx = ecx - 2f * kappa * a * dcx, ny = ecy - 2f * kappa * a * dcy;
            float ex = 2f * n * nx / w2, ey = 2f * n * ny / w2;
            float gn2 = 1f + 4f * kappa * kappa * a * a;
            float lapE = 2f * (gn2 - 2f * kappa * n) / w2;
            float eDotA = -4f * n * kappa * a / w2;
            p += amp * g * tau;
            gx += amp * (g1 * tau * ex + g * tau1 * dcx);
            gy += amp * (g1 * tau * ey + g * tau1 * dcy);
            lap += amp * (tau * (g2 * (ex * ex + ey * ey) + g1 * lapE) + 2f * g1 * tau1 * eDotA + g * tau2);
        }

        // a frame gradient -> east / north (CycloneTemplates.FrameToEastNorth); 0 within 1 m of T
        private static void FrameToEastNorth(float rho, float sbf, float cbf, float hs, float R, float gamma, float gx, float gy, out float dpdE,
            out float dpdN)
        {
            dpdE = 0f;
            dpdN = 0f;
            if (!(rho > 1f)) return;
            float dRho = gx * sbf + gy * cbf;
            float dBeta = hs * rho * (gx * cbf - gy * sbf);
            float c = rho / R;
            float tang = dBeta / (R * Fm.Max(Fm.Sin(c), 1e-9f));
            float sg = Fm.Sin(gamma), cg = Fm.Cos(gamma);
            dpdE = dRho * sg + tang * cg;
            dpdN = dRho * cg - tang * sg;
        }

        // the geostrophic wind (reference m/s) of a body pressure gradient with the Coriolis cap and the tanh saturation
        private static void Balanced(float ge, float gn, float sh, float rho, float fe, float vsat, out float ug, out float vg)
        {
            float gE = ge / sh, gN = gn / sh;
            ug = -gN / rho * fe;
            vg = gE / rho * fe;
            float vgm = Fm.Sqrt(ug * ug + vg * vg);
            if (vgm > 1e-9f)
            {
                float sc = vsat * Fm.Tanh(vgm / vsat) / vgm;
                ug *= sc;
                vg *= sc;
            }
        }
    }

    // THE PACKED SKELETON AS AN RDF FIELD (the float twin's field, for the CPU prediction of the GPU parity). slots: SlotCount x SlotFloats
    // floats (lattice index mod SlotCount); keyLattice: the keyframe's lattice index (UT / LatticeSeconds).
    internal sealed class PackedRdfField : IRdfField
    {
        private readonly float[] slots, body, wind;
        private readonly RdfSchedule sch;
        private readonly long keyLattice;
        private readonly SkeletonBody b;

        internal PackedRdfField(SkeletonBody body, float[] packedSlots, float[] bodyConstants, RdfSchedule schedule, long keyframeLatticeIndex)
        {
            b = body;
            wind = body.Wind.GpuPack();
            slots = packedSlots;
            this.body = bodyConstants;
            sch = schedule;
            keyLattice = keyframeLatticeIndex;
        }

        public object NewScratch() { return null; }

        public void Eval(object scratch, int step, double age, double latRad, double lonRad, int level, out double east, out double north, out double w,
            out double zetaAbs)
        {
            int sa, sb;
            double t;
            SkeletonRdfField.Slots(sch, step, age, out sa, out sb, out t);
            float e, n, ww, z;
            One(step, sa, age, latRad, lonRad, level, out e, out n, out ww, out z);
            if (sb != sa)
            {
                float e2, n2, w2, z2, ft = (float)t;
                One(step, sb, age, latRad, lonRad, level, out e2, out n2, out w2, out z2);
                e += (e2 - e) * ft;
                n += (n2 - n) * ft;
                ww += (w2 - ww) * ft;
                z += (z2 - z) * ft;
            }
            east = e;
            north = n;
            w = ww;
            zetaAbs = z;
        }

        private void One(int step, int s, double age, double latRad, double lonRad, int level, out float e, out float n, out float w, out float z)
        {
            int off = s == 0 ? sch.StartOffset[step] : (s == 1 ? sch.MidOffset[step] : sch.EndOffset[step]);
            int slot = RdfPackLayout.SlotOf(keyLattice - off);
            double slotAge = SkeletonRdfField.SlotAge(sch, step, s);
            PackedSkeleton.Eval(slots, slot * RdfPackLayout.SlotFloats, body, b.Ref, wind, (float)latRad, (float)lonRad, level, (float)(slotAge - age),
                (la, lo) => (float)b.WaterAt(la, lo), (la, lo) => (float)b.HEffAt(la, lo), out e, out n, out w, out z);
        }

        public double WaterAt(double latRad, double lonRad) { return b.WaterAt(latRad, lonRad); }

        public double HEffAt(double latRad, double lonRad) { return b.HEffAt(latRad, lonRad); }

        public ClimateTable Climate { get { return b.Climate; } }

        public double SpeedFactor { get { return b.SpeedFactor; } }

        public BodyParameters.BodyWeather Weather { get { return b.RequiredWeather; } }

        public double SaturationQ(double latRad, double zE) { return RdfReference.SaturationQ(b.RequiredWeather, latRad, zE); }
    }
}
