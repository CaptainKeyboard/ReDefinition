// THE REGIME DIAGNOSIS ON THE GPU (S0 P20b; D-P20-1 "the diagnosis' HLSL twin as the GPU keyframe pass writing I1"; P2-v4 4.0 point 3).
// Twin of src/Atmospheres/Regime/RegimeDiagnosis.cs (double reference) and of the skeleton sample it reads (Skeleton.Sample at the
// keyframe's snapshot, EXACTLY per texel, D-REAL-1: not from the 64^2 rasters). Same operations in the same order, in float. Constants:
// REG_<name> = RegimeReference.<name> (tests/ReDefinition.Tests/Atmospheres/Regime/P20bRegimeGpuTests.cs compares every define).
// Needs RdfSkeleton.cginc (the packed snapshot, body constants, L0 raster reads, SR_* constants), RdfTraceCommon.cginc (RDF_* column
// constants) and I1Shared.cginc (I1ColumnCover, the shared column rule of D-P20-2 (2)) included first.
// D-FIELD-1: the output is the weather state of the texel; nothing here places or draws a cloud.
#ifndef REDEFINITION_I1_REGIME_INCLUDED
#define REDEFINITION_I1_REGIME_INCLUDED

// ---- RegimeReference
#define REG_ClosureA 17.16
#define REG_ClosureB 0.95
#define REG_CuSatCover 0.45
#define REG_LhfCoupledW 50.0
#define REG_LhfDecoupledW 100.0
#define REG_BulkCe 1.1e-3
#define REG_SeaQsFactor 0.98
#define REG_AlphaQCoupled 0.155
#define REG_AlphaQDecoupled 0.295
#define REG_LclSpanE 5000.0
#define REG_WSheetE 0.02
#define REG_WNsE 0.03
#define REG_CcShare 0.1
#define REG_StableLoK 2.0
#define REG_StableHiK 8.0
#define REG_StShareMax 0.4
#define REG_StLoK 2.0
#define REG_StHiK 8.0
#define REG_WtgLoDeg 25.0
#define REG_WtgHiDeg 40.0
#define REG_LclPerK 125.0
#define REG_CapeDepthE 5000.0
#define REG_CapeDeepJ 800.0
#define REG_TrigZMax 4.0
#define REG_TrigBoundFactor 2.0
#define REG_TrigRhoMax 0.95
#define REG_DeepRhSlope 15.6
#define REG_DeepRhOnset 0.603
#define REG_DeepRainFullMmDay 8.0
#define REG_ShallowSpanK 12.0
#define REG_BlMoistLo 0.5
#define REG_BlMoistHi 0.9
#define REG_CbFreeMax 0.20
#define REG_CbOrgMax 0.70
#define REG_WOrgE 0.05
#define REG_AnvilPerCb 1.5
#define REG_StBaseLand 500.0
#define REG_StBaseOcean 400.0
#define REG_ScBaseLand 1000.0
#define REG_ScBaseOcean 600.0
#define REG_CuBaseLand 1100.0
#define REG_CuBaseOcean 600.0
#define REG_CbBaseLand 1000.0
#define REG_CbBaseOcean 500.0
#define REG_StDepthE 400.0
#define REG_ScDepthE 400.0
#define REG_CuDepthMinE 500.0
#define REG_CuDepthSpanE 1500.0
#define REG_NsBaseE 900.0
#define REG_NsTopE 6000.0
#define REG_AcBaseE 3300.0
#define REG_AcTopE 3900.0
#define REG_AsBaseE 3500.0
#define REG_AsTopE 5800.0
#define REG_CcBaseE 7000.0
#define REG_CcTopE 7500.0
#define REG_CsBaseE 7000.0
#define REG_CsTopE 9500.0
#define REG_CiBaseE 8000.0
#define REG_CiTopE 9800.0
#define REG_CbTopMinE 6000.0
#define REG_CbTopSpanE 5000.0
#define REG_GroundClearE 1000.0
#define REG_BlDepthDefaultE 1000.0
#define REG_ConvRainLandMmH 10.2
#define REG_ConvRainOceanMmH 5.8
#define REG_StratRainMmH 1.8
#define REG_StratAreaShare 0.73
#define REG_CuRainEffOcean 0.35
#define REG_CuRainEffLand 0.0
#define REG_NsAscentK 0.05335
#define REG_DrizzleMmH 0.03
#define REG_BgSnowPa 5.6
#define REG_BgRainPa 13.2
#define REG_BgAloftMinPa 2.0
#define REG_BgIpA 66.0
#define REG_BgFzraA 46.0
#define REG_BgSlope 0.66
#define REG_BgSnowNa 600.0
#define REG_AnomTopE 3000.0
#define REG_WarmNoseK 10.0
#define REG_WarmNoseZE 1200.0
#define REG_WarmNoseWE 600.0
#define REG_ProfileDzE 100.0
#define REG_ProfileTopE 6000.0
#define REG_FogRhLo 0.95
#define REG_FogRadRhLo 0.92
#define REG_FogWarmK 3.0
#define REG_FogCalmE 3.0
#define REG_FogNightShare 0.5
#define REG_FogDepthE 200.0
#define REG_FogVisOnsetM 1000.0
#define REG_FogVisDenseM 100.0
#define REG_ClearVisM 50000.0
// g, c_p, R_d, R_v, L_v, kappa: the body's composition table (RdfTraceCommon.cginc COMP_*, D-MOD-1 G3)
#define REG_G COMP_G
#define REG_Cp COMP_Cp
#define REG_Rd COMP_Rd
#define REG_Rv COMP_Rv
#define REG_Lv COMP_Lv
#define REG_Kappa COMP_Kappa

#define REG_Ci 0
#define REG_Cc 1
#define REG_Cs 2
#define REG_Ac 3
#define REG_As 4
#define REG_Ns 5
#define REG_Sc 6
#define REG_St 7
#define REG_Cu 8
#define REG_Cb 9

// ---------------------------------------------------------------- the skeleton at the texel (Skeleton.Sample's fields the diagnosis reads)
// Out (body units, as SkeletonSample): w[3] (BL top, mid, jet), the MCS and TC parts of w at the mid level, the thermal anomaly (K), the
// warm-front nearness, the winds at the four I1 heights. Slot `slot` at its own UT (no shift). One pass over the systems: SkelEval's
// terms (RdfSkeleton.cginc) for all three levels at once plus CycloneTemplates.Evaluate's T anomaly and warm-front rim, and the level-0
// wind (the level-1 balanced wind turned by surface friction, Skeleton.Sample).
// P21: dryMid / dryHigh, the moisture template's drying aloft (TemplateOutput.DryMid / DryHigh: max over the systems of the warm sector's
// 0.5 ws and the cold sector's 0.3 cs); read by the warp tier's RH only.
struct SkelRegimeOut
{
    float w[3];
    float wMcsMid, wTcMid, tAnom, warmFront;
    float2 wind[4];
    float dryMid, dryHigh;
    // the mid level's w terms (body m/s; read only by the probe kernel RegimeSkelProbe): front (asc + env - dry), belts, highs, TC, MCS,
    // Ekman, orographic, w before the mass balance, the balance's compensation, asc, env, desc
    float probe[12];
};

// THE WARP TIER'S HEAD SPIRALS (P21; RdfPack.PackTierHeads): per packed template (K, Phi0, PhiMax, 0). Read only when warpTier is true
// (a literal at every call site, so the full classes' kernel never reads it).
StructuredBuffer<float4> _RegTierHeads;

// warpTier: the warp tier's stamped log-spiral head arm and dry spiral (Skeleton.Sample warpTier, CycloneTemplates.Evaluate) instead of the
// full classes' broad head
SkelRegimeOut SkelRegime(int slot, float3 pv, float lat, float lon, bool warpTier)
{
    SkelRegimeOut so;
    float R = RDF_B(0), Sh = RDF_B(1), Sv = RDF_B(2), St = RDF_B(3), SF = RDF_B(4), WF = RDF_B(5), minW = RDF_B(6), minWL2 = RDF_B(7);
    float texelM = RDF_B(8), highAx = RDF_B(9), omegaE = RDF_B(10);
    int flags = (int)RDF_B(11);
    float zl3[3] = { RDF_B(22), RDF_B(23), RDF_B(24) };
    float sinLat = sin(lat), cosLat = cos(lat);
    int o = slot * RDF_SlotFloat4;
    float4 h0 = _RdfSlots[o], h1 = _RdfSlots[o + 1];
    float declLag = h0.x;
    int nT = (int)h0.y, nH = (int)h0.z, nC = (int)h0.w, nM = (int)h1.x;
    float4 phA = _RdfSlots[o + 2], phB = _RdfSlots[o + 3], phC = _RdfSlots[o + 4], phD = _RdfSlots[o + 5];

    // ---- belts
    float itczLat = SR_ItczSeasonFactor * declLag;
    float la = abs(lat);
    float moist = RdfWaterAt(lat, lon);
    float beltLat = lat - itczLat;
    float beltW2 = SR_BeltWidth2, subOff = 0.0, subW2 = SR_SubWidth2;
    if (abs(beltLat) < 0.9)
    {
        // GEN-1 item 4: the 3-degree meander and the 0.8-1.25 width modulation (Belts.At)
        float mer = 0.0198 * sin(lon + phA.x) + 0.0148 * sin(2.0 * lon + phA.y) + 0.0105 * sin(3.0 * lon + phA.z) + 0.0073 * sin(4.0 * lon + phA.w);
        beltLat -= mer + 0.9 * itczLat * (1.0 - moist);
        float wmv = clamp(1.0 + 0.154 * sin(3.0 * lon + phC.w) + 0.096 * sin(5.0 * lon + phB.x), 0.8, 1.25);
        beltW2 = SR_BeltWidth2 * wmv * wmv;
    }
    else beltLat = 9.0;
    if (la < 1.3)
    {
        subOff = 0.08 * sin(2.0 * lon + phC.x) + 0.06 * sin(3.0 * lon + phC.y) + 0.04 * sin(5.0 * lon + phC.z);
        subW2 = 0.0256 * (1.4 + 0.5 * sin(4.0 * lon + phD.x));
    }
    float belt = exp(-(beltLat * beltLat) / beltW2);
    float e1 = SR_SubtropicalLatDeg * RDF_DEG + subOff;
    float sub = exp(-((la - e1) * (la - e1)) / subW2);
    {
        float ax = highAx, ay = 0.45 * ax, sum = 0.0;
        [loop] for (int hemi = 0; hemi < 2; hemi++)
        {
            float hsH = hemi == 0 ? 1.0 : -1.0;
            float latH = hsH * (SR_SubtropicalLatDeg * RDF_DEG + SR_BeltSeasonFactor * hsH * declLag);
            [loop] for (int k = 0; k < 3; k++)
            {
                float dx = RdfWrapPi(lon - RDF_B(12 + hemi * 3 + k)) * R * cosLat - 0.3 * ax;
                float dy = (lat - latH) * R;
                float e = dx * dx / (ax * ax) + dy * dy / (ay * ay);
                if (e < 9.0) sum += exp(-e);
            }
        }
        sub = max(0.4 * sub, min(1.0, sum));
    }

    // ---- cyclone templates (all three levels; T anomaly and warm-front rim)
    float asc[3] = { 0.0, 0.0, 0.0 }, envS[3] = { 0.0, 0.0, 0.0 }, bandA[3] = { 0.0, 0.0, 0.0 };
    float desc = 0.0, tAnom = 0.0, warmFront = 0.0, dryMid = 0.0, dryHigh = 0.0;
    // the warm-conveyor masks (GEN-1 item 1, CycloneTemplates.WcbMasks; max over templates)
    float ms = 0.0, mb = 0.0;
    // the templates' own compensating descent at the mid / high level (GENERATOR-DESIGN 5.1 (C), CycloneTemplates.CompShape; summed)
    float tComp1 = 0.0, tComp2 = 0.0;
    float2 g1 = 0, g2 = 0, g3 = 0;
    // the line trough's part of the level-1 gradient (D-GF-76: kept out of the orographic lift's wind)
    float2 gTr1 = 0;
    float lap1 = 0.0;
    [loop] for (int i = 0; i < nT; i++)
    {
        int p = o + RDF_TemplateBase + i * RDF_TemplateStride;
        float4 A = _RdfSlots[p], Bq = _RdfSlots[p + 1];
        float3 tc = A.xyz;
        float rot = A.w, L = Bq.x, hs = Bq.y;
        int fl = (int)Bq.z;
        bool sk = (fl & 1) != 0, headOnly = (fl & 2) != 0;
        float4 fr = RdfFrameVec(pv, tc, R);
        float4 Cq = _RdfSlots[p + 2], Dq = _RdfSlots[p + 3], Eq = _RdfSlots[p + 4], Fq = _RdfSlots[p + 5];
        float4 Gq = _RdfSlots[p + 6], Hq = _RdfSlots[p + 7], Iq = _RdfSlots[p + 8], Jq = _RdfSlots[p + 9];
        if (fr.x < Bq.w || fr.y > Cq.x) continue;
        float rho = fr.y, bb = fr.z, gamma = fr.w;
        float bm = hs > 0.0 ? bb : RDF_PI - bb;
        float bf = bm + rot;
        float sbf = sin(bf), cbf = cos(bf);
        float x = rho * sbf, y = rho * cbf;
        float GM = Cq.y, GO = Cq.z, GD = Cq.w, GF = Dq.x, GB = Dq.y, GS = Dq.z;
        float amp = Dq.w, pAmp = Eq.x, bk = Eq.y, wSys = Eq.z, clipLat = Eq.w;
        float sTc = Fq.x, cTc = Fq.y, kappa = Fq.z, lc = Fq.w, wc = Gq.x;
        float sTw = Gq.y, cTw = Gq.z, ds = Gq.w, cc = Hq.x, x0 = Hq.y, lw = Hq.z;
        float cx = Hq.w, cy = Iq.x, rh = Iq.y, dsAx = Iq.z, dsAy = Iq.w, omg = Jq.x, wsMean = Jq.y;
        float envAmp = Jq.z, envRing = Jq.w;

        float fade = 1.0 - GD;
        float clip = RdfSmooth(clipLat - 0.1745, clipLat, hs * lat);
        float frontsOn = headOnly ? 0.0 : fade * clip;
        float nearOn = frontsOn * min(1.0, wSys);
        // cold-front band
        float along = x * -sTc + y * -cTc;
        float n = x * cTc + y * -sTc - kappa * along * along;
        if (frontsOn > 0.0 && along > -wc && along < lc + wc)
        {
            float eL = max(0.25 * wc, minW), eT = max(0.5 * wc, minW);
            float prof = n >= 0.0 ? 1.0 - RdfSmooth(0.25 * wc, 0.25 * wc + eL, n) : 1.0 - RdfSmooth(0.5 * wc, 0.5 * wc + eT, -n);
            float taper = RdfSmooth(-0.05 * lc, 0.15 * lc, along) * (1.0 - RdfSmooth(0.85 * lc, lc, along));
            float fracture = 1.0;
            if (sk && GF > 0.0)
            {
                float fa = along / (0.6 * L);
                fracture = 1.0 - 0.9 * GF * exp(-fa * fa);
            }
            float band = prof * taper * frontsOn * fracture;
            if (band > 0.0)
            {
                float tBand = 1.0 - 0.6 * saturate(along / lc);
                [unroll] for (int m = 0; m < 3; m++)
                {
                    RdfSlab(asc[m], amp * band, 0.05, tBand, zl3[m]);
                    RdfSlab(bandA[m], amp * band, 0.05, tBand, zl3[m]);
                }
            }
        }
        // warm-front shield and its rim (the front nearness)
        float xw = x * sTw + y * cTw, d = x * -cTw + y * sTw;
        float dc = d - 0.25 * (xw - 0.45 * lw) * (xw - 0.45 * lw) / L;
        if (frontsOn > 0.0 && xw > -0.35 * L && xw < lw + 0.2 * L && d > -(0.35 * ds + 2.0 * minW))
        {
            float q = (xw - x0) / lw;
            float edge = ds * (1.0 + cc * (1.0 - q * q));
            float ax0 = (xw - 0.45 * lw) / (0.62 * lw);
            edge *= 1.0 - 0.45 * min(1.0, ax0 * ax0);
            if (edge < 0.3 * ds) edge = 0.3 * ds;
            float rel = d / edge, relRim = dc / edge;
            float e = minW / edge;
            float hwA = 0.62 * lw * (1.0 - 0.45 * rel * rel);
            float axw = (xw - 0.45 * lw) / hwA;
            float taper = axw < 0.0 ? 1.0 - RdfSmooth(0.35, 1.0, -axw) : 1.0 - RdfSmooth(0.15, 1.0, axw);
            float eRim = max(0.2, e);
            float a = amp * RdfSmooth(0.02 - eRim, 0.02, relRim) * (1.0 - RdfSmooth(1.0 - e, 1.0, rel)) * taper * frontsOn;
            if (a > 0.0)
            {
                [unroll] for (int m = 0; m < 3; m++) RdfSlab(asc[m], a, 0.75 * saturate(rel), 1.0, zl3[m]);
            }
        }
        if (frontsOn > 0.0)
        {
            float sw = 0.15 * ds + minW;
            float taperN = RdfSmooth(-0.35 * L, 0.25 * L, xw) * (1.0 - RdfSmooth(0.55 * lw, lw + 0.2 * L, xw));
            float rim = exp(-(d * d) / (sw * sw)) * taperN * nearOn;
            if (rim > warmFront) warmFront = rim;
        }
        // head
        float hx = x - cx, hy = y - cy;
        float hr = sqrt(hx * hx + hy * hy);
        float headOn = headOnly ? 1.0 : (GM + GO + GD);
        if (headOn > 0.0 && hr < rh + 3.0 * (0.25 * rh + minW))
        {
            if (warpTier)
            {
                // WARP TIER ONLY: the stamped log-spiral arm and the dry spiral (CycloneTemplates.Evaluate warpTier)
                float4 th = _RegTierHeads[i];
                float psi = RdfAtan2(hy, hx);
                float arm = RdfLogSpiral(hr, psi, rh, th.x, th.y, th.z, minW) * headOn;
                if (arm > 0.0)
                {
                    [unroll] for (int m = 0; m < 3; m++) RdfSlab(asc[m], amp * arm, 0.05, 1.0, zl3[m]);
                }
                if (th.z > RDF_PI)
                {
                    float dryArm = RdfLogSpiral(hr, psi, rh * exp(-th.x * RDF_PI), th.x, th.y, th.z - RDF_PI, 4.0 * minW) * headOn * 0.9;
                    desc = max(desc, dryArm);
                }
            }
            else
            {
                float g = hr / (0.6 * rh);
                float head = exp(-g * g) * headOn;
                if (head > 1e-4)
                {
                    [unroll] for (int m = 0; m < 3; m++) RdfSlab(asc[m], amp * head, 0.05, 1.0, zl3[m]);
                }
            }
        }
        // Shapiro-Keyser bent-back front and seclusion
        if (sk && (GB > 0.0 || GS > 0.0))
        {
            float rb = 0.7 * rh, wb = max(0.12 * L, minW);
            float dr = (hr - rb) / wb;
            if (dr * dr < 16.0)
            {
                float start = RdfAtan2(-cy, -cx);
                float ext = min(RDF_TWO_PI, GB * 1.5 * RDF_PI + GS * 0.5 * RDF_PI);
                float phi = RdfAtan2(hy, hx) - start;
                phi -= RDF_TWO_PI * floor(phi / RDF_TWO_PI);
                float arc = RdfSmooth(0.0, 0.3, phi) * (1.0 - RdfSmooth(ext - 0.5, ext, phi));
                float a = 0.8 * amp * exp(-dr * dr) * arc * fade;
                if (a > 0.0)
                {
                    [unroll] for (int m = 0; m < 3; m++) RdfSlab(asc[m], a, 0.05, 0.8, zl3[m]);
                }
            }
            if (GS > 0.0)
            {
                float core = 1.0 - RdfSmooth(0.25 * rb, 0.5 * rb, hr);
                desc = max(desc, 0.6 * GS * core);
            }
        }
        // envelope: level 0 the pair, the mid / high levels the core alone (GENERATOR-DESIGN 5.1 (C))
        if (envAmp > 0.0)
        {
            float ea = SR_EnvelopeCoreL * L, eb = SR_EnvelopeRingL * L, r2 = rho * rho;
            float fd = 1.0 - RdfSmooth(3.0 * L, 4.0 * L, rho);
            float core = exp(-r2 / (ea * ea)) * fd;
            envS[0] += envAmp * (core - envRing * exp(-r2 / (eb * eb)) * fd) * RdfWindowZ(0.05, 0.7, zl3[0]);
            envS[1] += envAmp * core * RdfWindowZ(0.05, 0.7, zl3[1]);
            envS[2] += envAmp * core * RdfWindowZ(0.05, 0.7, zl3[2]);
        }
        // the template's own compensating descent (CycloneTemplates.SetCompensation / CompShape, GENERATOR-DESIGN 5.1 (C))
        {
            float4 Kq = _RdfSlots[p + 10];
            if (Kq.x > 0.0 || Kq.y > 0.0)
            {
                float csh = RdfCompShape(x, y, rho, n, L, wc, dsAx, dsAy, hs, minW);
                tComp1 += Kq.x * csh;
                tComp2 += Kq.y * csh;
            }
        }
        // dry slot
        if (!headOnly && (GM + GO + GD) > 0.0)
        {
            float al = (x * dsAx + y * dsAy) / L;
            if (al > 0.0 && al < 1.1)
            {
                float perpM = abs(-x * dsAy + y * dsAx - 0.3 * hs * al * al * L);
                float hwM = (0.08 + 0.3 * sqrt(al)) * L, eD = max(0.5 * hwM, 2.0 * minW);
                float eA = max(0.2, 2.0 * minW / L);
                float dsv = (1.0 - RdfSmooth(hwM - eD, hwM, perpM)) * RdfSmooth(0.0, eA, al) * (1.0 - RdfSmooth(1.1 - eA, 1.1, al)) * (GM + GO + GD) * 0.95;
                desc = max(desc, dsv);
            }
        }
        // warm sector
        float env15 = exp(-(rho * rho) / (2.25 * L * L));
        float ws = headOnly ? 0.0 : RdfSmooth(0.0, wc, n) * RdfSmooth(0.0, max(0.35 * ds, 3.0 * minW), -dc) * env15 * fade;
        if (ws > 0.0)
        {
            [unroll] for (int m = 0; m < 3; m++) RdfSlab(asc[m], 0.3 * omg * ws, 0.0, 0.12, zl3[m]);
            dryMid = max(dryMid, 0.5 * ws);
            dryHigh = max(dryHigh, 0.5 * ws);
        }
        // the warm-conveyor masks
        if (!headOnly) RdfWcbMasks(rho, n, dc, L, Cq.x, fade, wc, ds, minW, ms, mb);
        // cold sector's drying aloft (CycloneTemplates.Evaluate: 0.3 cs)
        {
            float csv = headOnly ? 0.0 : RdfSmooth(-2.0 * wc, -6.0 * wc, n) * exp(-(rho * rho) / (4.0 * L * L)) * (GM + GO + GD);
            dryMid = max(dryMid, 0.3 * csv);
            dryHigh = max(dryHigh, 0.3 * csv);
        }
        // temperature anomaly (CycloneTemplates.Evaluate)
        if (!headOnly)
        {
            float wsT = 0.5 * (1.0 + RdfTanh(n / wc)) * 0.5 * (1.0 + RdfTanh(-d / (0.15 * ds)));
            tAnom += 0.6 * bk * exp(-(rho * rho) / (4.0 * L * L)) * (wsT - wsMean) * fade;
        }
        // pressure bumps, levels 1-3
        [unroll] for (int k = 1; k < 4; k++)
        {
            float tilt = k == 1 ? SR_CycloneLevelTilt1 : (k == 2 ? SR_CycloneLevelTilt2 : SR_CycloneLevelTilt3);
            float xs = x + tilt * L;
            float gx = 0.0, gy = 0.0, lap = 0.0, tgx = 0.0, tgy = 0.0, tl = 0.0;
            RdfBump(xs, y, cx, cy, 0.6 * L, -pAmp, gx, gy, lap);
            if (!headOnly)
            {
                RdfBump(xs, y, 1.6 * L, 0.0, 0.8 * L, 0.6 * pAmp, gx, gy, lap);
                float bx = 0.5 * lc * -sTc - 0.8 * L * cTc, by = 0.5 * lc * -cTc - 0.8 * L * -sTc;
                RdfBump(xs, y, bx, by, 0.6 * L, 0.4 * pAmp, gx, gy, lap);
                RdfLineTrough(xs, y, sTc, cTc, kappa, lc, wc, SK_LineTroughPAmp * pAmp * fade, tgx, tgy, tl);
                gx += tgx;
                gy += tgy;
                lap += tl;
            }
            float2 dp = 0, tdp = 0;
            if (rho > 1.0)
            {
                float c = rho / R;
                float scc = R * max(sin(c), 1e-9);
                float sg = sin(gamma), cg = cos(gamma);
                float dRho = gx * sbf + gy * cbf;
                float tang = hs * rho * (gx * cbf - gy * sbf) / scc;
                dp = float2(dRho * sg + tang * cg, dRho * cg - tang * sg);
                if (k == 1)
                {
                    float tRho = tgx * sbf + tgy * cbf;
                    float tTang = hs * rho * (tgx * cbf - tgy * sbf) / scc;
                    tdp = float2(tRho * sg + tTang * cg, tRho * cg - tTang * sg);
                }
            }
            if (k == 1) { g1 += SR_CycloneLevelAmp1 * dp; lap1 += lap; gTr1 += SR_CycloneLevelAmp1 * tdp; }
            else if (k == 2) g2 += SR_CycloneLevelAmp2 * dp;
            else g3 += SR_CycloneLevelAmp3 * dp;
        }
    }

    // the meridional cells; rev 7b: the masks act only in the extratropical cells (Skeleton.Sample: M x (c0 + c3))
    float4 cw = RdfCellWeights(lat, declLag);
    ms *= cw.x + cw.w;
    mb *= cw.x + cw.w;

    // ---- anticyclones
    float wHigh[3] = { 0.0, 0.0, 0.0 };
    [loop] for (int ih = 0; ih < nH; ih++)
    {
        int p = o + RDF_HighBase + ih * RDF_HighStride;
        float4 A = _RdfSlots[p], Bq = _RdfSlots[p + 1];
        float hLat = A.x, hLon = A.y;
        float dx = RdfWrapPi(lon - hLon) * R * cosLat, dy = (lat - hLat) * R;
        float ax2 = A.z * A.z, ay2 = A.w * A.w;
        float e = dx * dx / ax2 + dy * dy / ay2;
        if (e >= SK_HighCut) continue;
        float3 g = RdfCompactGauss(e, SK_HighCut);
        float wgt = g.x;
        float2 hg = float2(Bq.x * g.y * 2.0 * dx / ax2, Bq.x * g.y * 2.0 * dy / ay2);
        lap1 += Bq.x * (g.z * (4.0 * dx * dx / (ax2 * ax2) + 4.0 * dy * dy / (ay2 * ay2)) + g.y * (2.0 / ax2 + 2.0 / ay2));
        g1 += SR_HighLevelAmp1 * hg;
        g2 += SR_HighLevelAmp2 * hg;
        g3 += SR_HighLevelAmp3 * hg;
        if (Bq.y > 0.5)
        {
            // GEN-1 item 1: the mid / high levels' high subsidence x (1 - M_s) x (1 + R_h) (Skeleton.Sample)
            wHigh[0] -= 0.5 * SR_WHighE * Bq.z * wgt;
            float hm = SR_WHighE * Bq.z * wgt * (1.0 - ms) * (1.0 + Bq.w);
            wHigh[1] -= hm;
            wHigh[2] -= hm;
        }
    }

    // ---- tropical cyclones
    float wTc[3] = { 0.0, 0.0, 0.0 };
    float zetaTc = 0.0;
    float2 t0 = 0, t1 = 0, t2 = 0, t3 = 0;
    [loop] for (int ic = 0; ic < nC; ic++)
    {
        int p = o + RDF_TcBase + ic * RDF_TcStride;
        float4 A = _RdfSlots[p], Bq = _RdfSlots[p + 1], Cq = _RdfSlots[p + 2], Dq = _RdfSlots[p + 3];
        float3 cc = A.xyz;
        float hsC = Bq.x, rmwE = Bq.y, dpE = Bq.z, bH = Bq.w, win = Cq.x;
        int bands = (int)Cq.y;
        float kS = Cq.z, phi0 = Cq.w, outer = Dq.x, rmwM = Dq.y, reach = Dq.z, fAbs = Dq.w;
        float4 fr = RdfFrameVec(pv, cc, R);
        if (fr.x < cos(min(RDF_PI, reach / R))) continue;
        float r = fr.y, bearing = fr.z, gamma = fr.w;
        float taper = 1.0 - RdfSmooth((1.0 - SR_TcPressureTaper) * reach, reach, r);
        win *= taper;
        float rn = r / rmwM;
        float ew = (rn - 1.0) / SR_TcEyewallWidth;
        float eyewall = SR_WTcEyewallE * exp(-ew * ew);
        float eye = SR_WTcEyeE * (1.0 - RdfSmooth(SR_TcEyeIn, SR_TcEyeOut, rn));
        float psi = RDF_HALF_PI - bearing;
        if (hsC < 0.0) psi = -psi;
        float band = 0.0;
        [loop] for (int kb = 0; kb < bands; kb++)
        {
            float ampB = kb == 0 ? 1.0 : SR_TcSecondaryBandAmp;
            float v = RdfLogSpiral(r, psi, outer, kS, phi0 + RDF_TWO_PI * kb / bands, SR_TcBandTurns * RDF_PI, minWL2) * ampB;
            if (v > band) band = v;
        }
        band *= RdfSmooth(SR_TcBandStartLo, SR_TcBandStartHi, r / rmwM);
        float bandW = SR_WTcBandE * band;
        wTc[0] += win * (eyewall + eye + bandW);
        wTc[1] += win * (eyewall + eye + bandW);
        wTc[2] += win * (eyewall + eye + SR_TcBandJetShare * bandW);
        float rE = r * Sh;
        float vBody = RdfHolland(rE, rmwE, bH, dpE, fAbs) * SF * taper;
        float sg = sin(gamma), cg = cos(gamma);
        float tE = -cg * hsC, tN = sg * hsC;
        float inflow = SR_TcInflowDeg * RDF_DEG, ci = cos(inflow), si = sin(inflow);
        t0 += SR_TcLevelFactor0 * vBody * float2(ci * tE - si * sg, ci * tN - si * cg);
        t1 += SR_TcLevelFactor1 * vBody * float2(ci * tE - si * sg, ci * tN - si * cg);
        t2 += SR_TcLevelFactor2 * vBody * float2(tE, tN);
        t3 += SR_TcLevelFactor3 * vBody * float2(tE, tN);
        float rv = rE > 100.0 ? rE : 100.0;
        float hv = 0.01 * rv;
        float v0 = RdfHolland(rv, rmwE, bH, dpE, fAbs);
        float dv = (RdfHolland(rv + hv, rmwE, bH, dpE, fAbs) - RdfHolland(rv - hv, rmwE, bH, dpE, fAbs)) / (2.0 * hv);
        zetaTc += (dv + v0 / rv) * hsC * win;
    }

    // ---- MCS and squall lines (per level)
    float mcs[3] = { 0.0, 0.0, 0.0 };
    [loop] for (int im = 0; im < nM; im++)
    {
        int p = o + RDF_McsBase + im * RDF_McsStride;
        float4 A = _RdfSlots[p], Bq = _RdfSlots[p + 1], Cq = _RdfSlots[p + 2];
        float mLat = A.x, mLon = A.y;
        float dx = RdfWrapPi(lon - mLon) * R * cosLat, dy = (lat - mLat) * R;
        float ca = A.z, sa = A.w, asp = Bq.x, rad = Bq.y, stv = Bq.z;
        float reachM = SR_McsReach * rad * asp;
        if (dx * dx + dy * dy > reachM * reachM) continue;
        float invAlong = 1.0 / (rad * asp), invAcross = asp / rad;
        float px = (dx * ca + dy * sa) * invAlong, py = (-dx * sa + dy * ca) * invAcross;
        float r2 = px * px + py * py;
        float r2L = r2;
        if (Bq.w > 0.5)
        {
            float dxL = dx - Cq.x * SR_SquallLeadShare * rad / asp;
            float qx = (dxL * ca + dy * sa) * invAlong, qy = (-dxL * sa + dy * ca) * invAcross;
            r2L = qx * qx + qy * qy;
        }
        mcs[0] = max(mcs[0], stv * exp(-r2L));
        mcs[1] = max(mcs[1], stv * exp(-r2 / 1.44));
        mcs[2] = max(mcs[2], stv * exp(-r2 / 2.56));
    }

    // ---- balanced flow + climatological wind + TC at the four I1 heights
    float fCap = 2.0 * omegaE * sin(SR_CoriolisCapDeg * RDF_DEG);
    float f0 = 2.0 * omegaE * sinLat;
    float fe = f0 / (f0 * f0 + fCap * fCap);
    float vsat = SR_SaturationJetFactor * SR_JetSpeedE;
    float hsP = lat < 0.0 ? -1.0 : 1.0;
    float jetDeg = SR_JetLatDeg + SR_BeltSeasonFactor * hsP * declLag / RDF_DEG;
    float dd = la / RDF_DEG;
    float tt = (dd - SR_TradeLatDeg) / SR_TradeWidthDeg, wwv = (dd - jetDeg) / SR_WesterlyWidthDeg;
    float pp = (dd - SR_PolarEasterlyLatDeg) / SR_PolarEasterlyWidthDeg;
    float et = exp(-tt * tt);
    float u0 = -SR_TradeSteerE * et + SR_WesterlySurfaceE * exp(-wwv * wwv) - SR_PolarEasterlyE * exp(-pp * pp);
    float v0c = -(2.0 * RdfSmooth(-2.0 * RDF_DEG, 2.0 * RDF_DEG, lat) - 1.0) * SR_TradeEquatorwardE * et;
    float jw = (dd - jetDeg) / SR_JetWidthDeg;
    float jet = SR_JetSpeedE * exp(-jw * jw);
    float2 b1 = RdfBalanced(g1.x, g1.y, Sh, SR_AirDensityE, fe, vsat);
    float2 b2 = RdfBalanced(g2.x, g2.y, Sh, SR_AirDensityE, fe, vsat);
    float2 b3 = RdfBalanced(g3.x, g3.y, Sh, SR_AirDensityE, fe, vsat);
    // level 0: levels 0 and 1 share the untilted pattern (cyclone amp 1, highs HighLevelAmp(0) = HighLevelAmp(1)); surface friction turn
    float trn = SR_FrictionTurnDeg * RDF_DEG, cr = cos(trn), sr = sin(trn);
    float2 b0 = float2(SR_FrictionSpeed * (cr * b1.x - hsP * sr * b1.y), SR_FrictionSpeed * (hsP * sr * b1.x + cr * b1.y));
    so.wind[0] = float2(SF * (SR_LevelSurfaceFactor0 * u0 + SR_LevelJetFactor0 * jet) + SF * b0.x + t0.x, SF * (SR_LevelSurfaceFactor0 * v0c) + SF * b0.y + t0.y);
    so.wind[1] = float2(SF * (SR_LevelSurfaceFactor1 * u0 + SR_LevelJetFactor1 * jet) + SF * b1.x + t1.x, SF * (SR_LevelSurfaceFactor1 * v0c) + SF * b1.y + t1.y);
    so.wind[2] = float2(SF * (SR_LevelSurfaceFactor2 * u0 + SR_LevelJetFactor2 * jet) + SF * b2.x + t2.x, SF * b2.y + t2.y);
    so.wind[3] = float2(SF * (SR_LevelSurfaceFactor3 * u0 + SR_LevelJetFactor3 * jet) + SF * b3.x + t3.x, SF * b3.y + t3.y);

    // ---- Ekman pumping
    float fE = 2.0 * omegaE * sinLat;
    float af = max(abs(fE), fCap);
    float lapE = lap1 / (Sh * Sh);
    float ek = sqrt(SR_EkmanViscosityE / (2.0 * af));
    float dfdy = abs(fE) > fCap ? 2.0 * omegaE * cosLat * hsP / (R * Sh) : 0.0;
    float flux = -1.5 / af * dfdy * g1.y / Sh;
    float wEk = WF * ek * ((lapE + flux) / (SR_AirDensityE * af) + zetaTc * hsP);

    // ---- orographic lift (level-1 wind)
    float wOro = 0.0;
    if ((flags & 2) != 0)
    {
        // zero over sea; over land ramped in over one texel's height change (Skeleton.Sample, P21C merge check item 3)
        float hh = RdfHEffAt(lat, lon);
        if (hh > 0.0)
        {
            float dLon = texelM / (R * max(cosLat, 1e-6)), dLat = texelM / R;
            float dhdx = (RdfHEffAt(lat, lon + dLon) - RdfHEffAt(lat, lon - dLon)) / (2.0 * texelM);
            float dhdy = (RdfHEffAt(lat + dLat, lon) - RdfHEffAt(lat - dLat, lon)) / (2.0 * texelM);
            // the level-1 wind without the line trough's balanced part (Skeleton.Sample, D-GF-76)
            float2 bo = RdfBalanced(g1.x - gTr1.x, g1.y - gTr1.y, Sh, SR_AirDensityE, fe, vsat);
            float2 w1 = float2(SF * (SR_LevelSurfaceFactor1 * u0 + SR_LevelJetFactor1 * jet) + SF * bo.x + t1.x, SF * (SR_LevelSurfaceFactor1 * v0c) + SF * bo.y + t1.y);
            float uE = sqrt(w1.x * w1.x + w1.y * w1.y) * Sh / St;
            float frn = uE / (SR_BruntE * hh * Sv);
            float ramp = min(1.0, hh / (sqrt(dhdx * dhdx + dhdy * dhdy) * texelM));
            wOro = ramp * min(1.0, frn) * (w1.x * dhdx + w1.y * dhdy);
        }
    }

    // ---- w per level with the mass balance per meridional cell
    float4 rj = _RdfSlots[o + RDF_SubRFloat / 4];
    float subR = rj.x * cw.x + rj.y * cw.y + rj.z * cw.z + rj.w * cw.w;
    [unroll] for (int m = 0; m < 3; m++)
    {
        // GEN-1 item 1 (Skeleton.Sample), mid / high levels: the band at WBandE, the dry slot, the templates' own compensation (5.1 (C)) and
        // the subtropical subsidence x (1 - M_s), the latter renormalised per cell (R_j); the cell-wide remainder by the raw w's descent
        // weight alone (rev 7, Skeleton.Balance)
        float wFront, wBelt;
        if (m == 0)
        {
            wFront = SR_WFrontE * (asc[m] + envS[m]) - SR_WDryE * desc;
            wBelt = SR_WBeltE * belt - 0.5 * SR_WSubE * sub;
        }
        else
        {
            wFront = max(SR_WFrontE * asc[m], SR_WBandE * bandA[m]) + SR_WFrontE * envS[m] - (SR_WDryE * desc + (m == 1 ? tComp1 : tComp2)) * (1.0 - ms);
            wBelt = SR_WBeltE * belt - SR_WSubE * sub * (1.0 - ms) * (1.0 + subR);
        }
        float share = m == 0 ? 1.0 : (m == 1 ? 0.5 : 0.0);
        float w = (wFront + wBelt + wHigh[m] + wTc[m] + mcs[m]) * WF + share * (wEk + wOro);
        float4 cab = _RdfSlots[o + RDF_BalanceFloat / 4 + m];
        float comp = cab.x * cw.x + cab.y * cw.y + cab.z * cw.z + cab.w * cw.w;
        so.w[m] = w - comp * (1.0 - RdfSmooth(0.0, SR_BalanceAscentE * WF, w));
        if (m == 1)
        {
            so.probe[0] = wFront * WF;
            so.probe[1] = wBelt * WF;
            so.probe[2] = wHigh[m] * WF;
            so.probe[3] = wTc[m] * WF;
            so.probe[4] = mcs[m] * WF;
            so.probe[7] = w;
            so.probe[8] = comp * (1.0 - RdfSmooth(0.0, SR_BalanceAscentE * WF, w));
            so.probe[9] = asc[m];
            so.probe[10] = envS[m];
            so.probe[11] = desc;
        }
    }
    so.probe[5] = wEk;
    so.probe[6] = wOro;
    so.wMcsMid = mcs[1] * WF;
    so.wTcMid = wTc[1] * WF;
    so.tAnom = tAnom;
    so.warmFront = warmFront;
    so.dryMid = dryMid;
    so.dryHigh = dryHigh;
    return so;
}

// ---------------------------------------------------------------- the I11 forced regimes (twin I11Force.Apply)
// per force k (at most 2): [4k] centre unit vector (P16 frame) + radius (body m); [4k + 1] RH low, mid, high + edge share; [4k + 2] w low,
// mid, high (reference m/s) + active (1); [4k + 3] x the forced decoupled share D (I11Force.ForcedDecoupled), y the forced deep drive
// (I11Force.ForcedDeep). The host fills only the forces active at the keyframe UT.
float4 _RegForce[8];
// Setup excess offset, ocean and land conditional rates, enabled flag.
float4 _RegDeepClimate[9];

// RegimeDiagnosis.Smooth (0 below a, 1 above b)
float RegSmoothF(float a, float b, float x)
{
    float t = (x - a) / (b - a);
    if (t <= 0.0) return 0.0;
    if (t >= 1.0) return 1.0;
    return t * t * (3.0 - 2.0 * t);
}

// dForce: the forced decoupled share (x value, y weight; I11Force.Apply's dValue / dWeight; _RegForce[4 k + 3].x = ForcedDecoupled, P21C)
// and the forced deep drive (z value, w weight; deepValue / deepWeight; _RegForce[4 k + 3].y = ForcedDeep, D-P21C-8)
void RegApplyForces(float3 pv, float bodyR, float wf, inout float3 rh, inout SkelRegimeOut s, inout float4 dForce, out float2 weights)
{
    weights = 0.0;
    [unroll] for (int k = 0; k < 2; k++)
    {
        float4 a = _RegForce[4 * k], b = _RegForce[4 * k + 1], c = _RegForce[4 * k + 2], e = _RegForce[4 * k + 3];
        if (!(c.w > 0.5)) continue;
        float d = RdfAtan2(length(cross(pv, a.xyz)), dot(pv, a.xyz)) * bodyR;
        float g = 1.0 - RegSmoothF(b.w * a.w, a.w, d);
        if (!(g > 0.0)) continue;
        if (k == 0) weights.x = g;
        else weights.y = g;
        rh += (b.xyz - rh) * g;
        s.w[0] += (c.x * wf - s.w[0]) * g;
        s.w[1] += (c.y * wf - s.w[1]) * g;
        s.w[2] += (c.z * wf - s.w[2]) * g;
        dForce.x = dForce.x * (1.0 - g) + e.x * g;
        dForce.y = 1.0 - (1.0 - dForce.y) * (1.0 - g);
        dForce.z = dForce.z * (1.0 - g) + e.y * g;
        dForce.w = 1.0 - (1.0 - dForce.w) * (1.0 - g);
    }
}

// ---------------------------------------------------------------- the column (RegimeDiagnosis section 1)
float RegSmooth(float a, float b, float x)
{
    float t = (x - a) / (b - a);
    if (t <= 0.0) return 0.0;
    if (t >= 1.0) return 1.0;
    return t * t * (3.0 - 2.0 * t);
}

float RegRamp(float a, float b, float x)
{
    if (x <= a) return 0.0;
    if (x >= b) return 1.0;
    return (x - a) / (b - a);
}

float RegLerp(float land, float ocean, float water) { return land + (ocean - land) * water; }

// the body's column (D-MOD-1 G2; RdfTraceCommon.cginc RdfColumn = GeneratorColumn)
float RegTempK(float lat, float zE) { return RdfColumn(lat, zE).x; }
float RegPressure(float lat, float zE) { return exp(RdfColumn(lat, zE).y); }

float RegColumnT(float lat, float zE, float tAnomK, float warmFront)
{
    float t = RegTempK(lat, zE);
    float fade = 1.0 - RegSmooth(0.0, REG_AnomTopE, zE);
    float nose = REG_WarmNoseK * warmFront;
    float u = (zE - REG_WarmNoseZE) / REG_WarmNoseWE;
    return t + tAnomK * fade + nose * exp(-u * u) - 0.5 * nose * (1.0 - RegSmooth(0.0, REG_WarmNoseZE, zE));
}

float RegQs(float tK, float pHpa)
{
    float tc = tK - COMP_T0;
    float es = COMP_MagnusA * exp(COMP_MagnusB * tc / (tc + COMP_MagnusC));
    return COMP_Epsilon * es / max(pHpa - (1.0 - COMP_Epsilon) * es, 1e-3);
}

// GeneratorColumn.HeightOfPressure: ln p of the latitude's column, linear per height row, the end rows' slopes continued
float RegColumnLnPRow(int i, float f, int k)
{
    float lo = _RdfColumn[i * _RdfColumnZ + k].y, hi = _RdfColumn[(i + 1) * _RdfColumnZ + k].y;
    return lo + (hi - lo) * f;
}

float RegHeightOfPressure(float lat, float pHpa)
{
    int i;
    float f;
    RdfColumnLatCell(lat, i, f);
    float target = log(pHpa);
    float a = RegColumnLnPRow(i, f, 0);
    for (int k = 0; k < _RdfColumnZ - 1; k++)
    {
        float b = RegColumnLnPRow(i, f, k + 1);
        if (target >= b || k == _RdfColumnZ - 2)
        {
            float z0 = _RdfColumnAxes[_RdfColumnLat + k], z1 = _RdfColumnAxes[_RdfColumnLat + k + 1];
            return z0 + (target - a) / (b - a) * (z1 - z0);
        }
        a = b;
    }
    return _RdfColumnTop;
}

float RegMoistThetaGradient(float tK, float pHpa)
{
    float q = RegQs(tK, pHpa);
    return REG_G / REG_Cp * (1.0 - (1.0 + REG_Lv * q / (REG_Rd * tK)) / (1.0 + REG_Lv * REG_Lv * q / (REG_Cp * REG_Rv * tK * tK)));
}

float RegDewpoint(float tK, float rh)
{
    float tc = tK - COMP_T0;
    float es = COMP_MagnusA * exp(COMP_MagnusB * tc / (tc + COMP_MagnusC));
    float e = max(rh, 1e-3) * es;
    float l = log(e / COMP_MagnusA);
    return COMP_MagnusC * l / (COMP_MagnusB - l) + COMP_T0;
}

float RegEis(float lat, float z0E, float t0K, float rhLow, float tAnomK, float warmFront)
{
    float z700 = RegHeightOfPressure(lat, 700.0);
    float tLocal = RegColumnT(lat, z700, tAnomK, warmFront);
    float tEq = RegTempK(0.0, z700);
    float alat = abs(lat) * 180.0 / RDF_PI;
    float wtg = 1.0 - RegSmooth(REG_WtgLoDeg, REG_WtgHiDeg, alat);
    float t700 = tLocal + (tEq - RegTempK(lat, z700)) * wtg;
    float p0 = RegPressure(lat, z0E);
    float th0 = t0K * pow(1000.0 / p0, REG_Kappa), th700 = t700 * pow(1000.0 / 700.0, REG_Kappa);
    float lcl = z0E + REG_LclPerK * max(0.0, t0K - RegDewpoint(t0K, rhLow));
    float g850 = RegMoistThetaGradient(0.5 * (t0K + t700), 850.0);
    return th0 > 0.0 ? th700 - th0 - g850 * max(0.0, z700 - lcl) : 0.0;
}

// RegimeDiagnosis.Convective with the trigger's input (P21D): the moist-static-energy excess (J/kg) and dCAPE / d(excess)
void RegConvective(float lat, float z0E, float t0K, float rhLow, float tAnomK, float warmFront, out float indexK, out float cape, out float excessJ,
    out float capePerJ)
{
    float zm = z0E + REG_CapeDepthE;
    float p0 = RegPressure(lat, z0E), pm = RegPressure(lat, zm);
    float tm = RegColumnT(lat, zm, tAnomK, warmFront);
    float hb = REG_Cp * t0K + REG_G * z0E + REG_Lv * saturate(rhLow) * RegQs(t0K, p0);
    float qm = RegQs(tm, pm);
    float hm = REG_Cp * tm + REG_G * zm + REG_Lv * qm;
    float moist = 1.0 + REG_Lv * REG_Lv * qm * COMP_Epsilon / (REG_Cp * REG_Rd * tm * tm);
    excessJ = hb - hm;
    capePerJ = REG_G / (REG_Cp * moist * tm) * REG_CapeDepthE;
    indexK = (hb - hm) / (REG_Cp * moist);
    cape = indexK > 0.0 ? REG_G * indexK / tm * REG_CapeDepthE : 0.0;
}

// the deep-convection moisture factor M(r) = min(1, P_d(r) / P_full) (RegimeDiagnosis.DeepMoisture; Bretherton et al. 2004 pp. 1519, 1521)
float RegDeepMoisture(float r) { return min(1.0, exp(REG_DeepRhSlope * (r - REG_DeepRhOnset)) / REG_DeepRainFullMmDay); }

// ---------------------------------------------------------------- the trigger over the unresolved spread (P21D; RegimeDiagnosis.DeepDrive)
// 5-point Gauss-Legendre (A&S 1964 Table 25.4; RegimeReference.GlX / GlW)
static const float REG_GlX[5] = { -0.9061798459386640, -0.5384693101056831, 0.0, 0.5384693101056831, 0.9061798459386640 };
static const float REG_GlW[5] = { 0.2369268850561891, 0.4786286704993665, 0.5688888888888889, 0.4786286704993665, 0.2369268850561891 };

// the normal tail Q(x), x >= 0: Hart 1968 algorithm 5666 (RegimeDiagnosis.NormTail: the same function)
float RegNormTail(float xAbs)
{
    if (xAbs > 37.0) return 0.0;
    float e = exp(-0.5 * xAbs * xAbs);
    if (xAbs < 7.07106781186547)
    {
        float n = 3.52624965998911e-02 * xAbs + 0.700383064443688;
        n = n * xAbs + 6.37396220353165;
        n = n * xAbs + 33.912866078383;
        n = n * xAbs + 112.079291497871;
        n = n * xAbs + 221.213596169931;
        n = n * xAbs + 220.206867912376;
        float d = 8.83883476483184e-02 * xAbs + 1.75566716318264;
        d = d * xAbs + 16.064177579207;
        d = d * xAbs + 86.7807322029461;
        d = d * xAbs + 296.564248779674;
        d = d * xAbs + 637.333633378831;
        d = d * xAbs + 793.826512519948;
        d = d * xAbs + 440.413735824752;
        return e * n / d;
    }
    float b = xAbs + 0.65;
    b = xAbs + 4.0 / b;
    b = xAbs + 3.0 / b;
    b = xAbs + 2.0 / b;
    b = xAbs + 1.0 / b;
    return e / b / 2.506628274631;
}

float RegNormCdf(float x) { return x > 0.0 ? 1.0 - RegNormTail(x) : RegNormTail(-x); }

// Phi(b) - Phi(a), a <= b, from the far-side tails (RegimeDiagnosis.NormBetween)
float RegNormBetween(float a, float b)
{
    if (a >= 0.0) return RegNormTail(a) - RegNormTail(b);
    if (b <= 0.0) return RegNormTail(-b) - RegNormTail(-a);
    return 1.0 - RegNormTail(-a) - RegNormTail(b);
}

float RegNormPdf(float x) { return 0.39894228 * exp(-0.5 * x * x); }

// E[smoothstep(0, c, Y)], Y ~ N(m, s^2) (RegimeDiagnosis.ExpectedSmooth: the same closed form and guards)
float RegExpectedSmooth(float m, float s, float c)
{
    if (!(s >= 1e-6 * c)) return RegSmooth(0.0, c, m);
    float al = -m / s, be = (c - m) / s;
    if (al > 8.0) return 0.0;
    if (be < -8.0) return 1.0;
    float pa = RegNormPdf(al), pb = RegNormPdf(be), z = RegNormBetween(al, be);
    float m2 = (m * m + s * s) * z + s * (m * pa - (c + m) * pb);
    float m3 = (m * m * m + 3.0 * m * s * s) * z + s * ((m * m + 2.0 * s * s) * pa - (c * c + c * m + m * m + 2.0 * s * s) * pb);
    return saturate(3.0 * m2 / (c * c) - 2.0 * m3 / (c * c * c) + (be >= 0.0 ? RegNormTail(be) : 1.0 - RegNormTail(-be)));
}

// THE FREE DEEP-CONVECTION DRIVE (RegimeDiagnosis.DeepDrive): the law's expected value over the trigger's unresolved spread (RdfTriggerSpread);
// conditional: the drive given the trigger (the Cb top)
float RegDeepDrive(float excessJ, float capePerJ, float r, float lat, float water, out float conditional)
{
    float oh, sh, orr, sr, rho;
    RdfTriggerSpread(lat, water, oh, sh, orr, sr, rho);
    [branch] if (_RegDeepClimate[0].w > 0.0)
    {
        int4 idx;
        float4 w;
        RdfBandWeights(lat, idx, w);
        float3 climate = w.x * _RegDeepClimate[idx.x].xyz + w.y * _RegDeepClimate[idx.y].xyz
                       + w.z * _RegDeepClimate[idx.z].xyz + w.w * _RegDeepClimate[idx.w].xyz;
        float mean = excessJ + (oh + climate.x);
        float probability = sh > 0.0 ? RegNormCdf(mean / sh) : (mean > 0.0 ? 1.0 : 0.0);
        conditional = probability > 0.0 ? lerp(saturate(climate.z), saturate(climate.y), saturate(water)) : 0.0;
        return probability * conditional;
    }
    if (!(sh > 0.0) && !(sr > 0.0))
    {
        float x = excessJ + oh;
        float d0 = RegSmooth(0.0, REG_CapeDeepJ, x > 0.0 ? capePerJ * x : 0.0) * RegDeepMoisture(saturate(r + orr));
        conditional = x > 0.0 ? d0 : 0.0;
        return d0;
    }
    rho = clamp(rho, -REG_TrigRhoMax, REG_TrigRhoMax);
    float sc = sh * sqrt(1.0 - rho * rho), sum = 0.0, trig = 0.0, mass = 0.0;
    // the r integral: composite 5-point Gauss-Legendre on [-TrigZMax, TrigZMax], split at 0 and at M's cap (RegimeDiagnosis.DeepDrive)
    float rc = REG_DeepRhOnset + log(REG_DeepRainFullMmDay) / REG_DeepRhSlope - r - orr;
    float zc = sr > 0.0 ? clamp(rc / sr, -REG_TrigZMax, REG_TrigZMax) : (rc >= 0.0 ? REG_TrigZMax : -REG_TrigZMax);
    float b1 = min(0.0, zc), b2 = max(0.0, zc);
    [loop] for (int seg = 0; seg < 3; seg++)
    {
        float lo = seg == 0 ? -REG_TrigZMax : (seg == 1 ? b1 : b2), hi = seg == 0 ? b1 : (seg == 1 ? b2 : REG_TrigZMax);
        float h = 0.5 * (hi - lo), mid = 0.5 * (hi + lo);
        if (!(h > 0.0)) continue;
        [unroll] for (int i = 0; i < 5; i++)
        {
            float z = mid + h * REG_GlX[i];
            float wz = h * REG_GlW[i] * RegNormPdf(z);
            float mu = excessJ + oh + rho * sh * z;
            mass += wz;
            sum += wz * RegExpectedSmooth(capePerJ * mu, capePerJ * sc, REG_CapeDeepJ) * RegDeepMoisture(saturate(r + orr + sr * z));
            trig += wz * (sc > 0.0 ? RegNormCdf(mu / sc) : (mu > 0.0 ? 1.0 : 0.0));
        }
    }
    float d = sum / mass, p = trig / mass;
    conditional = p > 0.0 ? saturate(d / p) : 0.0;
    return d;
}

float RegWetBulb(float tK, float pHpa, float rh)
{
    float q = saturate(rh) * RegQs(tK, pHpa);
    float lo = tK - 40.0, hi = tK;
    [loop] for (int i = 0; i < 30; i++)
    {
        float m = 0.5 * (lo + hi);
        float f = REG_Cp * (tK - m) - REG_Lv * (RegQs(m, pHpa) - q);
        if (f > 0.0) hi = m;
        else lo = m;
    }
    return 0.5 * (lo + hi);
}

float RegColumnRh(float zE, float z0E, float rhL, float rhM, float rhH)
{
    float zl = z0E + RdfLevelRef(0), zm = max(RdfLevelRef(1), zl + 1.0), zh = max(RdfLevelRef(2), zm + 1.0);
    if (zE <= zl) return rhL;
    if (zE <= zm) return rhL + (rhM - rhL) * (zE - zl) / (zm - zl);
    if (zE <= zh) return rhM + (rhH - rhM) * (zE - zm) / (zh - zm);
    return rhH;
}

// the wet-bulb freezing level (reference m above sea level); the step count is an integer (the C# loop adds 100 m in double)
float RegWetBulbFreezingLevel(float lat, float z0E, float rhL, float rhM, float rhH, float tAnomK, float warmFront)
{
    float zPrev = z0E, fPrev = 0.0;
    int steps = (int)floor((RDF_TropopauseE - z0E) / REG_ProfileDzE);
    [loop] for (int k = 0; k <= steps; k++)
    {
        float z = z0E + k * REG_ProfileDzE;
        float tw = RegWetBulb(RegColumnT(lat, z, tAnomK, warmFront), RegPressure(lat, z), RegColumnRh(z, z0E, rhL, rhM, rhH)) - 273.15;
        if (tw <= 0.0)
        {
            if (k == 0) return z0E;
            return zPrev + (z - zPrev) * fPrev / max(fPrev - tw, 1e-9);
        }
        zPrev = z;
        fPrev = tw;
    }
    return RDF_TropopauseE;
}

// Bourgouin's area method on the column: rain, snow, sleet-freezing fractions
void RegPrecipType(float lat, float z0E, float tAnomK, float warmFront, out float rain, out float snow, out float sleet)
{
    float a0 = 0.0, a1 = 0.0, a2 = 0.0;
    int seg = 0, sign0 = 0, sgn = 0;
    float tB = RegColumnT(lat, z0E, tAnomK, warmFront), pB = RegPressure(lat, z0E);
    float thB = tB * pow(1000.0 / pB, REG_Kappa);
    int steps = (int)ceil((REG_ProfileTopE - z0E) / REG_ProfileDzE);
    [loop] for (int k = 0; k < steps && seg < 3; k++)
    {
        float zt = z0E + (k + 1) * REG_ProfileDzE;
        float tT = RegColumnT(lat, zt, tAnomK, warmFront), pT = RegPressure(lat, zt);
        float thT = tT * pow(1000.0 / pT, REG_Kappa);
        float tm = 0.5 * (tB + tT) - 273.15;
        int s = tm > 0.0 ? 1 : -1;
        if (sgn == 0)
        {
            sgn = s;
            sign0 = s;
        }
        else if (s != sgn)
        {
            seg++;
            sgn = s;
            if (seg >= 3) break;
        }
        float a = REG_Cp * abs(tm) * log(thT / thB);
        if (seg == 0) a0 += a;
        else if (seg == 1) a1 += a;
        else a2 += a;
        tB = tT;
        thB = thT;
    }
    rain = 0.0;
    snow = 0.0;
    sleet = 0.0;
    if (sign0 < 0)
    {
        if (a1 < REG_BgAloftMinPa || a0 > REG_BgSnowNa) snow = 1.0;
        else sleet = 1.0;
        return;
    }
    if (seg >= 2 && a2 >= REG_BgAloftMinPa)
    {
        float ip = RegRamp(REG_BgFzraA + REG_BgSlope * a2, REG_BgIpA + REG_BgSlope * a2, a1);
        float melt = RegRamp(REG_BgSnowPa, REG_BgRainPa, a0);
        rain = (1.0 - ip) + ip * melt;
        sleet = ip * (1.0 - melt);
        return;
    }
    float r = RegRamp(REG_BgSnowPa, REG_BgRainPa, a0);
    rain = r;
    snow = 1.0 - r;
}

// ---------------------------------------------------------------- the closure and the mixed layer (P21C; RegimeDiagnosis' twins)
// Wood and Field 2000 Eq. 3 on the box ratio r = q_t / q_s,ref
// the threshold b the calibrated one of the height class and band (RdfCoverB, ClimateTable.CoverB; D-P21C-4)
float RegFraction(float r, float b) { return 0.5 * (1.0 + tanh(REG_ClosureA * (r - b))); }

// the one mixed-phase saturation reference of the RDF and the closure (RdfEsMix, P21C-A2 F2)
float RegEsRef(float tK) { return RdfEsMix(tK); }

float RegQsRef(float tK, float pHpa)
{
    float es = RegEsRef(tK);
    return COMP_Epsilon * es / max(pHpa - (1.0 - COMP_Epsilon) * es, 1e-3);
}

// THE COLUMN RELATIVE HUMIDITY r = W / W* of the three level RHs (RegimeDiagnosis.ColumnRh; Bretherton et al. 2004 p. 1519)
float RegColumnRh(float lat, float tAnomK, float warmFront, float hE, float z0, float z1, float z2, float3 rh)
{
    float top = RDF_TropopauseE;
    float b1 = min(0.5 * (z0 + z1), top), b2 = min(0.5 * (z1 + z2), top);
    float p0 = RegPressure(lat, hE), p1 = RegPressure(lat, b1), p2 = RegPressure(lat, b2), p3 = RegPressure(lat, top);
    float s0 = RegQsRef(RegColumnT(lat, z0, tAnomK, warmFront), RegPressure(lat, z0)) * max(0.0, p0 - p1);
    float s1 = RegQsRef(RegColumnT(lat, z1, tAnomK, warmFront), RegPressure(lat, z1)) * max(0.0, p1 - p2);
    float s2 = RegQsRef(RegColumnT(lat, z2, tAnomK, warmFront), RegPressure(lat, z2)) * max(0.0, p2 - p3);
    float sum = s0 + s1 + s2;
    return sum > 0.0 ? (saturate(rh.x) * s0 + saturate(rh.y) * s1 + saturate(rh.z) * s2) / sum : 0.0;
}


float RegLcl(float lat, float z0E, float t0K, float q)
{
    if (RegQsRef(t0K, RegPressure(lat, z0E)) <= q) return z0E;
    float lo = 0.0, hi = REG_LclSpanE;
    [loop] for (int i = 0; i < 32; i++)
    {
        float m = 0.5 * (lo + hi);
        float qs = RegQsRef(t0K - REG_G / REG_Cp * m, RegPressure(lat, z0E + m));
        if (qs > q) lo = m;
        else hi = m;
    }
    return z0E + 0.5 * (lo + hi);
}

// THE BOUNDARY-LAYER COLUMN (RegimeDiagnosis.BlColumn / Bl, P21C-A2 F1)
struct RegBlColumn
{
    float lat, hE, t0K, tAnomK, warmFront, ziE, zLclE, qBl, qFt, alphaQ, decoupled;
    // the bulk latent heat flux (W/m2; RegimeDiagnosis.BlColumn.Lhf: E = lhf / L_v, the Cu rain law)
    float lhf;
};

float RegBlQ(RegBlColumn c, float zE)
{
    if (zE >= c.ziE) return c.qFt;
    float zc = min(c.zLclE, c.ziE);
    if (zE <= zc || !(c.ziE > zc)) return c.qBl;
    return c.qBl + c.alphaQ * (c.qFt - c.qBl) * (zE - zc) / (c.ziE - zc);
}

// the box-mean T is the column's at every height (RegimeDiagnosis.BlColumn.T, P21C-A2 fix 3)
float RegBlT(RegBlColumn c, float zE) { return RegColumnT(c.lat, zE, c.tAnomK, c.warmFront); }

float RegBlRatio(RegBlColumn c, float zE) { return RegBlQ(c, zE) / RegQsRef(RegBlT(c, zE), RegPressure(c.lat, zE)); }

float RegBlSurfaceRh(RegBlColumn c) { return saturate(c.qBl / RegQsRef(c.t0K, RegPressure(c.lat, c.hE))); }

RegBlColumn RegBl(float lat, float hE, float water, float t0K, float tAnomK, float warmFront, float rhLow, float rhMid, float windE, float2 dForce)
{
    RegBlColumn c;
    c.lat = lat;
    c.hE = hE;
    c.t0K = t0K;
    c.tAnomK = tAnomK;
    c.warmFront = warmFront;
    float ziDepth = RdfZiE(lat, water);
    c.ziE = hE + ziDepth;
    float z0 = RdfArrivalZ(0, hE, ziDepth);
    c.qBl = saturate(rhLow) * RdfQs(lat, z0);
    c.qFt = saturate(rhMid) * RegQsRef(RegColumnT(lat, c.ziE, tAnomK, warmFront), RegPressure(lat, c.ziE));
    c.zLclE = RegLcl(lat, hE, t0K, c.qBl);
    float p0 = RegPressure(lat, hE);
    float lhf = p0 * 100.0 / (REG_Rd * t0K) * REG_Lv * REG_BulkCe * windE * max(0.0, REG_SeaQsFactor * RegQsRef(t0K, p0) - c.qBl);
    c.lhf = lhf;
    c.decoupled = RegSmooth(REG_LhfCoupledW, REG_LhfDecoupledW, lhf) * (1.0 - dForce.y) + dForce.x;
    c.alphaQ = REG_AlphaQCoupled + (REG_AlphaQDecoupled - REG_AlphaQCoupled) * c.decoupled;
    return c;
}

// ---------------------------------------------------------------- the steered deep cells (P22 round 2; twin CellSteering / CellSteeringPack)
// _RegCells: per cell two float4: (x, y, z unit vector in the kernels' frame, stage), (core radius, raining radius (body m), the core's
// conditional rate (mm/h), top (body m above sea level)). _RegCellIndex: [t] (t <= 1 536) the start of tile t's items relative to 1 537,
// then the items (cell numbers, list order). _RegCellParams: x the body's radius (m), y the grid's largest texel equal-area radius (m, at
// a face centre), z the grid's texels per face edge. An empty index (all starts 0) steers nothing.
StructuredBuffer<float4> _RegCells;
StructuredBuffer<uint> _RegCellIndex;
float4 _RegCellParams;
// (not REG_: these are CellSteeringPack's, P22RainLawTests compares them)
#define REGCELL_TILES 1536
#define REGCELL_FACE_TILES 16

struct RegCellSteer
{
    float core, convMmH, stratMmH, topM;
};

// the tile of texel t of the cube at n^2 per face (CellSteering.TileOfTexel; integers only)
uint RegCellTile(uint t, uint n)
{
    uint nn = n * n;
    uint face = t / nn, rest = t - face * nn;
    uint row = rest / n, col = rest - row * n;
    uint tr = (2u * REGCELL_FACE_TILES * row + REGCELL_FACE_TILES) / (2u * n), tc = (2u * REGCELL_FACE_TILES * col + REGCELL_FACE_TILES) / (2u * n);
    return (face * REGCELL_FACE_TILES + tr) * REGCELL_FACE_TILES + tc;
}

// the arc cosine as RdfAtan2 (the shader lint's only arc function)
float RegAcos(float x)
{
    float c = clamp(x, -1.0, 1.0);
    return RdfAtan2(sqrt(max(0.0, 1.0 - c * c)), c);
}

// CellSteering.LensShare: the share of the texel's equal-area disc (radius a) covered by a disc r at chord distance d
float RegLensShare(float r, float a, float d)
{
    if (!(r > 0.0) || d >= r + a) return 0.0;
    if (d <= abs(r - a))
    {
        float m = min(r, a);
        return m * m / (a * a);
    }
    float x1 = (d * d + r * r - a * a) / (2.0 * d * r);
    float x2 = (d * d + a * a - r * r) / (2.0 * d * a);
    float k = sqrt(max(0.0, (-d + r + a) * (d + r - a) * (d - r + a) * (d + r + a)));
    float area = r * r * RegAcos(x1) + a * a * RegAcos(x2) - 0.5 * k;
    return saturate(area / (RDF_PI * a * a));
}

// THE GATHER (CellSteering.GatherTile): the items of the texel's tile in list order, fixed order, no atomics
RegCellSteer RegGatherCells(float3 pv, uint tile)
{
    RegCellSteer s;
    s.core = 0.0;
    s.convMmH = 0.0;
    s.stratMmH = 0.0;
    s.topM = 0.0;
    uint i0 = _RegCellIndex[tile], i1 = _RegCellIndex[tile + 1u];
    // the texel's local equal-area radius (CellSteering.TexelRadiusAt: the equal-angle cube's area element m + |x y z|^2 / m^3)
    float3 q = abs(pv);
    float m = max(q.x, max(q.y, q.z)), sxyz = q.x * q.y * q.z;
    float bodyR = _RegCellParams.x, a = _RegCellParams.y * sqrt(m + sxyz * sxyz / (m * m * m));
    [loop] for (uint i = i0; i < i1; i++)
    {
        uint k = _RegCellIndex[REGCELL_TILES + 1u + i];
        float4 c = _RegCells[2u * k], e = _RegCells[2u * k + 1u];
        float d = bodyR * length(pv - c.xyz);
        if (d >= e.y + a) continue;
        float fc = RegLensShare(e.x, a, d), fs = RegLensShare(e.y, a, d);
        float ring = max(0.0, fs - fc);
        s.core += c.w * fc;
        s.convMmH += c.w * fc * e.z;
        s.stratMmH += c.w * ring * REG_StratRainMmH;
        if (fc > 0.0 && e.w > s.topM) s.topM = e.w;
    }
    return s;
}

// ---------------------------------------------------------------- the diagnosis (RegimeDiagnosis.Diagnose)
// The I1 record of one texel, unquantised (amount / base / top / tau per genus, the Half scalars in I1Layout.HalfScalars order, the byte
// scalars in I1Layout.ByteScalars order).
#define REG_HALVES 23
#define REG_BYTES 12
struct RegRecord
{
    float amount[I1_MAX_LAYERS];
    float baseM[I1_MAX_LAYERS];
    float topM[I1_MAX_LAYERS];
    float tauE[I1_MAX_LAYERS];
    float halves[REG_HALVES];
    float bytes[REG_BYTES];
};

void RegSetLayer(inout float b[I1_MAX_LAYERS], inout float t[I1_MAX_LAYERS], int g, float baseE, float topE, float clear)
{
    b[g] = max(baseE, clear);
    t[g] = b[g] + (topE - baseE);
}

void RegTauLandOcean(int g, out float land, out float ocean)
{
    if (g <= 2) { land = 5.0; ocean = 4.0; }
    else if (g <= 4) { land = 9.0; ocean = 5.0; }
    else if (g == 5) { land = 24.0; ocean = 19.0; }
    else if (g == 6) { land = 11.0; ocean = 7.0; }
    else if (g == 7) { land = 18.0; ocean = 12.0; }
    else if (g == 8) { land = 6.0; ocean = 4.0; }
    else { land = 11.0; ocean = 6.0; }
}

// inputs: the place, the surface (water share, h_eff body m), the RDF RH per level, the skeleton sample, the body's s_v /
// w factor / speed factor, the pattern velocity, the overlap rule's decorrelation length (body m), the east-basin sea-surface anomaly (K,
// RdfDsstAt)
RegRecord RegDiagnose(float lat, float water0, float hEffBodyM, float3 rh, float3 naturalRh, float4 dForce, float2 weights, SkelRegimeOut s,
    float sv, float wFactor, float speedFactor, float2 up, float lvBodyM, RegCellSteer cells, float dsst)
{
    RegRecord o;
    // the steered cells under a forced regime (D-P22-R2-4; RegimeDiagnosis): times (1 - the forced deep weight), no top at weight 1
    float cellW = 1.0 - dForce.w;
    cells.core *= cellW;
    cells.convMmH *= cellW;
    cells.stratMmH *= cellW;
    if (!(cellW > 0.0)) cells.topM = 0.0;
    float water = saturate(water0);
    float hE = max(0.0, hEffBodyM * sv);
    float wf = wFactor > 0.0 ? wFactor : 1.0;
    float wM = s.w[1] / wf, wH = s.w[2] / wf;
    // the column's anomaly term: air-mass anomaly + the east-basin sea-surface anomaly (GEN-1 item 3; RegimeDiagnosis); fog and the
    // cold-air-outbreak index keep the air-mass anomaly alone
    float airAnom = s.tAnom, tAnom = airAnom + dsst, warmFront = saturate(s.warmFront);

    // ---- 1. the column
    float t0 = RegColumnT(lat, hE, tAnom, warmFront);
    float sf = speedFactor > 0.0 ? speedFactor : 1.0;
    float wind0E = sqrt(s.wind[0].x * s.wind[0].x + s.wind[0].y * s.wind[0].y) / sf;
    RegBlColumn bl = RegBl(lat, hE, water, t0, tAnom, warmFront, rh.x, rh.y, wind0E, dForce.xy);
    float decoupled = bl.decoupled;
    float rhSfc = RegBlSurfaceRh(bl);
    float eis = RegEis(lat, hE, t0, rhSfc, tAnom, warmFront);
    float bIndex, cape, excessJ, capePerJ;
    RegConvective(lat, hE, t0, rhSfc, tAnom, warmFront, bIndex, cape, excessJ, capePerJ);
    float stable = RegSmooth(REG_StableLoK, REG_StableHiK, eis);
    float wetLow = RegSmooth(REG_BlMoistLo, REG_BlMoistHi, rhSfc);
    // the deep-convection moisture trigger on the column RH of the three RDF levels at their arrival heights (D-P21C-5 (A))
    float ziArr = RdfZiE(lat, water);
    float z0 = RdfArrivalZ(0, hE, ziArr), z1 = RdfArrivalZ(1, hE, ziArr), z2 = RdfArrivalZ(2, hE, ziArr);
    float rCol = RegColumnRh(lat, tAnom, warmFront, hE, z0, z1, z2, rh);

    // ---- 2. level fractions (P21C): low on the boundary-layer column (P21C-A2)
    // at h + 1 km, or at the BL top where the layer is shallower (P21C-A2 fix 1; RegimeDiagnosis)
    // the calibrated threshold per height class and band (RdfCoverB; D-P21C-4)
    float zLow = min(hE + RdfLevelRef(0), bl.ziE - 1.0);
    float3 threshold = float3(RdfCoverB(lat, 0), RdfCoverB(lat, 1), RdfCoverB(lat, 2));
    // I11 mixes the fractions of each endpoint in force order, including a partial force over a full core.
    float lastWeight = weights.y > 0.0 ? weights.y : weights.x;
    bool ramp = lastWeight > 0.0 && lastWeight < 1.0;
    RegBlColumn natural = bl;
    [branch] if (ramp)
        natural = RegBl(lat, hE, water, t0, tAnom, warmFront, naturalRh.x, naturalRh.y, wind0E, float2(0.0, 0.0));
    float fL = RegFraction(RegBlRatio(natural, zLow), threshold.x);
    // dForce.x is the premultiplied share of CumulusAlone (the only regime with D=1).
    bool cuCore = !ramp && dForce.x == 1.0;
    float fM = cuCore ? 0.0 : RegFraction(saturate(ramp ? naturalRh.y : rh.y), threshold.y);
    float fH = cuCore ? 0.0 : RegFraction(saturate(ramp ? naturalRh.z : rh.z), threshold.z);
    [branch] if (ramp)
    {
        [loop] for (int k = 0; k < 2; k++)
        {
            float g = k == 0 ? weights.x : weights.y;
            if (!(g > 0.0)) continue;
            float3 forcedRh = _RegForce[4 * k + 1].xyz;
            float2 forcedD = float2(_RegForce[4 * k + 3].x, 1.0);
            RegBlColumn forced = RegBl(lat, hE, water, t0, tAnom, warmFront, forcedRh.x, forcedRh.y, wind0E, forcedD);
            fL = lerp(fL, RegFraction(RegBlRatio(forced, zLow), threshold.x), g);
            fM = lerp(fM, forcedD.x == 1.0 ? 0.0 : RegFraction(saturate(forcedRh.y), threshold.y), g);
            fH = lerp(fH, forcedD.x == 1.0 ? 0.0 : RegFraction(saturate(forcedRh.z), threshold.z), g);
        }
    }

    // ---- 3. genera
    // the free deep drive over the trigger's spread (P21D); an I11 force sets its own deep-convective state (dForce.zw; RegimeDiagnosis);
    // the Cb top reads the conditional drive
    // D-P21D-6: the free component in the ramp uses surface and column RH before RegApplyForces.
    [branch] if (dForce.w > 0.0 && dForce.w < 1.0)
    {
        float indexNatural, capeNatural;
        RegConvective(lat, hE, t0, RegBlSurfaceRh(natural), tAnom, warmFront, indexNatural, capeNatural, excessJ, capePerJ);
        rCol = RegColumnRh(lat, tAnom, warmFront, hE, z0, z1, z2, naturalRh);
    }
    float deepCond;
    float deepFree = RegDeepDrive(excessJ, capePerJ, rCol, lat, water, deepCond);
    float deep = deepFree * (1.0 - dForce.w) + dForce.z;
    float deepTop = deepCond * (1.0 - dForce.w) + dForce.z;
    float wOrg = max(0.0, (s.wMcsMid + s.wTcMid) / wf);
    float cbOrg = REG_CbOrgMax * RegSmooth(0.0, REG_WOrgE, wOrg);
    // (P21D: (1 - S(EIS)) removed from the deep drive)
    float cbFree = REG_CbFreeMax * deep;
    float cb = 1.0 - (1.0 - cbFree) * (1.0 - cbOrg);
    if (dForce.x > 0.0)
    {
        // Mix endpoint unions as in RegimeDiagnosis, keeping the natural overlap term.
        cb = cbOrg * (1.0 - dForce.x) + cbFree * (1.0 - cbOrg);
        cbOrg *= 1.0 - dForce.x;
    }
    // option A' (P22 round 2): the Cb amount floored at the steered cells' core share
    cb = max(cb, saturate(cells.core));
    float ns = min(fM, fL) * RegSmooth(0.0, REG_WNsE, wM);
    float asA = (fM - ns) * RegSmooth(0.0, REG_WSheetE, wM);
    float ac = max(0.0, fM - ns - asA);
    float fLs = max(0.0, fL - ns);
    // the low cloud's form: cumuliform where decoupled OR no inversion, D_form = 1 - (1 - D) S (P21C merge check; RegimeDiagnosis)
    // the I11 force on the coupling sets the form too: (1 - w)(1 - S) + S (D - v) + v (RegimeDiagnosis)
    float formCu = (1.0 - dForce.y) * (1.0 - stable) + stable * (decoupled - dForce.x) + dForce.x;
    // the saturating cumulus law (GEN-1 item 3; RegimeDiagnosis): Cu = C_s (1 - exp(-x / C_s)) (1 - Cb), x = fLs D_form
    float cu = REG_CuSatCover * (1.0 - exp(-(fLs * formCu) / REG_CuSatCover)) * (1.0 - cb);
    float fStrat = fLs * (1.0 - formCu);
    float stShare = REG_StShareMax * RegSmooth(REG_StLoK, REG_StHiK, eis);
    float st = fStrat * stShare, sc = fStrat - st;
    float cs = fH * RegSmooth(0.0, REG_WSheetE, wH);
    float cc = REG_CcShare * (fH - cs);
    float anvil = min(max(0.0, 1.0 - fH), REG_AnvilPerCb * cb);
    float ci = max(0.0, fH - cs - cc) + anvil;
    o.amount[REG_Ci] = saturate(ci);
    o.amount[REG_Cc] = saturate(cc);
    o.amount[REG_Cs] = saturate(cs);
    o.amount[REG_Ac] = saturate(ac);
    o.amount[REG_As] = saturate(asA);
    o.amount[REG_Ns] = saturate(ns);
    o.amount[REG_Sc] = saturate(sc);
    o.amount[REG_St] = saturate(st);
    o.amount[REG_Cu] = saturate(cu);
    o.amount[REG_Cb] = saturate(cb);

    // ---- 4. heights, tau, total cover
    float baseE[I1_MAX_LAYERS] = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
    float topE[I1_MAX_LAYERS] = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
    float clear = hE + REG_GroundClearE;
    baseE[REG_St] = hE + RegLerp(REG_StBaseLand, REG_StBaseOcean, water);
    topE[REG_St] = baseE[REG_St] + REG_StDepthE;
    baseE[REG_Sc] = hE + RegLerp(REG_ScBaseLand, REG_ScBaseOcean, water);
    topE[REG_Sc] = baseE[REG_Sc] + REG_ScDepthE;
    baseE[REG_Cu] = hE + RegLerp(REG_CuBaseLand, REG_CuBaseOcean, water);
    topE[REG_Cu] = baseE[REG_Cu] + REG_CuDepthMinE + REG_CuDepthSpanE * RegSmooth(-REG_ShallowSpanK, REG_ShallowSpanK, bIndex);
    baseE[REG_Cb] = hE + RegLerp(REG_CbBaseLand, REG_CbBaseOcean, water);
    topE[REG_Cb] = min(RDF_TropopauseE, max(max(baseE[REG_Cb] + 1000.0, REG_CbTopMinE + REG_CbTopSpanE * max(deepTop, cbOrg / REG_CbOrgMax)),
        cells.topM * sv));
    baseE[REG_Ns] = hE + REG_NsBaseE;
    topE[REG_Ns] = max(REG_NsTopE, baseE[REG_Ns] + 2000.0);
    RegSetLayer(baseE, topE, REG_Ac, REG_AcBaseE, REG_AcTopE, clear);
    RegSetLayer(baseE, topE, REG_As, REG_AsBaseE, REG_AsTopE, clear);
    RegSetLayer(baseE, topE, REG_Cc, REG_CcBaseE, REG_CcTopE, clear);
    RegSetLayer(baseE, topE, REG_Cs, REG_CsBaseE, REG_CsTopE, clear);
    RegSetLayer(baseE, topE, REG_Ci, REG_CiBaseE, REG_CiTopE, clear);
    [unroll] for (int g = 0; g < I1_MAX_LAYERS; g++)
    {
        o.baseM[g] = baseE[g] / sv;
        o.topM[g] = topE[g] / sv;
        float tl, to;
        RegTauLandOcean(g, tl, to);
        o.tauE[g] = o.amount[g] > 0.0 ? RegLerp(tl, to, water) : 0.0;
    }
    float total = I1ColumnCover(o.amount, o.baseM, o.topM, lvBodyM);

    // ---- 5. precipitation (mm/h, real; P22 round 2, RegimeDiagnosis)
    float pNs = RegPressure(lat, baseE[REG_Ns]), pNt = RegPressure(lat, topE[REG_Ns]);
    float dq = max(0.0, RegQs(RegColumnT(lat, baseE[REG_Ns], tAnom, warmFront), pNs) - RegQs(RegColumnT(lat, topE[REG_Ns], tAnom, warmFront), pNt));
    float zNm = 0.5 * (baseE[REG_Ns] + topE[REG_Ns]);
    float rhoNs = RegPressure(lat, zNm) * 100.0 / (REG_Rd * RegColumnT(lat, zNm, tAnom, warmFront));
    float rNs = REG_NsAscentK * rhoNs * dq * 3600.0;
    float rCb = RegLerp(REG_ConvRainLandMmH, REG_ConvRainOceanMmH, water);
    float evapMmH = bl.lhf / REG_Lv * 3600.0;
    float lowCloud = o.amount[REG_Cu] + o.amount[REG_Sc] + o.amount[REG_St];
    float pCu = RegLerp(REG_CuRainEffLand, REG_CuRainEffOcean, water) * evapMmH * (lowCloud > 0.0 ? o.amount[REG_Cu] / lowCloud : 0.0);
    float rDr = REG_DrizzleMmH * wetLow;
    float pStrat = rNs * o.amount[REG_Ns] + cells.stratMmH;
    float pConv = cbOrg * rCb + cells.convMmH + pCu;
    float pDriz = (o.amount[REG_Sc] + o.amount[REG_St]) * rDr;
    float rate = pStrat + pConv + pDriz;
    float rainF = 0.0, snowF = 0.0, sleetF = 0.0;
    if (rate > 0.0) RegPrecipType(lat, hE, tAnom, warmFront, rainF, snowF, sleetF);

    // ---- 6. fog, regime scalars
    float2 w1 = s.wind[1];
    float windLowE = sqrt(w1.x * w1.x + w1.y * w1.y) / (speedFactor > 0.0 ? speedFactor : 1.0);
    float fogAdv = water * RegSmooth(REG_FogRhLo, 1.0, rhSfc) * RegSmooth(0.0, REG_FogWarmK, airAnom);
    float fogFront = RegSmooth(REG_FogRhLo, 1.0, rhSfc) * warmFront * (rate > 0.0 ? 1.0 : 0.0);
    float fogRad = (1.0 - water) * RegSmooth(REG_FogRadRhLo, 1.0, rhSfc) * saturate(1.0 - fL - fM) * (1.0 - RegSmooth(0.0, REG_FogCalmE, windLowE)) * REG_FogNightShare;
    float fog = max(fogAdv, max(fogFront, fogRad));
    float vis = REG_ClearVisM * pow(REG_FogVisOnsetM / REG_ClearVisM, RegSmooth(0.0, 0.05, fog)) * pow(REG_FogVisDenseM / REG_FogVisOnsetM, fog);
    float cao = water * RegSmooth(0.0, 4.0, -airAnom);
    float blTopE = max(o.amount[REG_Sc] > 0.0 ? topE[REG_Sc] : 0.0, max(o.amount[REG_St] > 0.0 ? topE[REG_St] : 0.0, o.amount[REG_Cu] > 0.0 ? baseE[REG_Cu] : 0.0));
    if (!(blTopE > hE)) blTopE = hE + REG_BlDepthDefaultE;

    // Half scalars (I1Layout.HalfScalars order)
    o.halves[0] = hEffBodyM;
    o.halves[1] = (blTopE - hE) / sv;
    o.halves[2] = (hE + REG_FogDepthE * fog) / sv;
    o.halves[3] = vis;
    [unroll] for (int k = 0; k < 4; k++)
    {
        o.halves[4 + 2 * k] = s.wind[k].x;
        o.halves[5 + 2 * k] = s.wind[k].y;
    }
    o.halves[12] = s.w[0];
    o.halves[13] = s.w[1];
    o.halves[14] = s.w[2];
    o.halves[15] = up.x;
    o.halves[16] = up.y;
    o.halves[17] = t0 - 273.15;
    o.halves[18] = RegWetBulbFreezingLevel(lat, hE, rhSfc, rh.y, rh.z, tAnom, warmFront) / sv;
    o.halves[19] = eis;
    o.halves[20] = cape;
    o.halves[21] = rate;
    o.halves[22] = 0.0;
    // byte scalars (I1Layout.ByteScalars order)
    o.bytes[0] = total;
    o.bytes[1] = saturate(rh.x);
    o.bytes[2] = saturate(rh.y);
    o.bytes[3] = saturate(rh.z);
    o.bytes[4] = rainF;
    o.bytes[5] = snowF;
    o.bytes[6] = sleetF;
    o.bytes[7] = rate > 0.0 ? pConv / rate : 0.0;
    o.bytes[8] = max(-1.0, min(1.0, 2.0 * stable * (1.0 - cao) - 1.0));
    o.bytes[9] = cb > 1e-9 ? saturate(cbOrg / cb) : 0.0;
    o.bytes[10] = ci > 1e-9 ? saturate(anvil / ci) : 0.0;
    o.bytes[11] = 0.0;
    return o;
}

// ---------------------------------------------------------------- the I1 record bytes (I1Layout.Pack)
uint RegUNorm8(float v) { return (uint)floor(saturate(v) * 255.0 + 0.5); }

uint RegSNorm8(float v) { int b = (int)floor(clamp(v, -1.0, 1.0) * 127.0 + 0.5); return (uint)b & 0xffu; }

uint RegTauLog8(float tau)
{
    if (!(tau > 0.0)) return 0u;
    float t = (log(max(tau, I1_TAU_MIN)) - log(I1_TAU_MIN)) / (log(I1_TAU_MAX) - log(I1_TAU_MIN));
    return min(255u, 1u + (uint)floor(min(1.0, t) * 254.0 + 0.5));
}

// writes byte value v (0..255) at byte offset off of the record words
void RegPutByte(inout uint words[30], uint off, uint v) { words[off >> 2] |= (v & 0xffu) << (8u * (off & 3u)); }

void RegPutHalf(inout uint words[30], uint off, float v) { words[off >> 2] |= (f32tof16(v) & 0xffffu) << (8u * (off & 3u)); }

void RegStore(RWByteAddressBuffer dst, uint texel, RegRecord r)
{
    uint words[30] = { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 };
    [unroll] for (int g = 0; g < I1_MAX_LAYERS; g++)
    {
        RegPutHalf(words, I1_OFF_BASE + 2u * g, r.baseM[g]);
        RegPutHalf(words, I1_OFF_TOP + 2u * g, r.topM[g]);
        RegPutByte(words, I1_OFF_AMOUNT + g, RegUNorm8(r.amount[g]));
        RegPutByte(words, I1_OFF_TAU + g, RegTauLog8(r.tauE[g]));
    }
    [unroll] for (int h = 0; h < REG_HALVES; h++) RegPutHalf(words, I1_OFF_H_EFF + 2u * h, r.halves[h]);
    [unroll] for (int b = 0; b < REG_BYTES; b++) RegPutByte(words, I1_OFF_TOTAL_COVER + b, b == 8 ? RegSNorm8(r.bytes[b]) : RegUNorm8(r.bytes[b]));
    // the body's particle class in the first pad byte (I1Layout.ParticleClassOffset; water 0, D-MOD-1 G3)
    RegPutByte(words, I1_OFF_PARTICLE_CLASS, (uint)COMP_Class);
    uint a = texel * I1_STRIDE;
    [unroll] for (int k = 0; k < 30; k++) dst.Store(a + 4u * k, words[k]);
}

// GPF-1 item 2 THE PACKED WEATHER STATE (twin src/Atmospheres/DensityField/Chain/FieldChainState.cs Pack, which decodes the stored record):
// from the record's QUANTISED values (RegStore's bytes and halves), so CPU and GPU agree bit for bit; the deck's weighted base / top in
// float in FieldChainState's order (Sc, St, Ns), `precise` (no contraction into mad)
// the record's half index of a scalar: its I1 byte offset past the first half (h_eff), the order RegStore writes the halves in
#define REG_HALF_U_P ((I1_OFF_U_P - I1_OFF_H_EFF) / 2)
#define REG_HALF_V_P ((I1_OFF_V_P - I1_OFF_H_EFF) / 2)
#define REG_HALF_PRECIP ((I1_OFF_PRECIP_RATE - I1_OFF_H_EFF) / 2)

void RegPack(RWStructuredBuffer<uint4> dst, uint texel, RegRecord r)
{
    const int deckG[3] = { 6, 7, 5 };   // Sc, St, Ns (OverlapRule GSc, GSt, GNs)
    uint deck8 = 0u;
    precise float amount = 0.0;
    precise float baseSum = 0.0;
    precise float topSum = 0.0;
    [unroll] for (int k = 0; k < 3; k++)
    {
        int g = deckG[k];
        uint b = RegUNorm8(r.amount[g]);
        deck8 += b;
        // (float)(1 / 255) as a multiply in both twins (a division by a literal may become one in the compiler)
        precise float a = (float)b * 0.00392156886;
        if (!(a > 0.0)) continue;
        amount += a;
        precise float wb = a * f16tof32(f32tof16(r.baseM[g]));
        precise float wt = a * f16tof32(f32tof16(r.topM[g]));
        baseSum += wb;
        topSum += wt;
    }
    deck8 = min(deck8, 255u);
    uint deckBase = amount > 0.0 ? (f32tof16(baseSum / amount) & 0xffffu) : (f32tof16(r.baseM[6]) & 0xffffu);
    uint deckTop = amount > 0.0 ? (f32tof16(topSum / amount) & 0xffffu) : (f32tof16(r.topM[6]) & 0xffffu);
    uint4 p;
    p.x = RegUNorm8(r.amount[8]) | (deck8 << 8) | (RegUNorm8(r.bytes[0]) << 16);
    p.y = (f32tof16(r.baseM[8]) & 0xffffu) | (deckBase << 16);
    p.z = deckTop | ((f32tof16(r.halves[REG_HALF_PRECIP]) & 0xffffu) << 16);
    p.w = (f32tof16(r.halves[REG_HALF_U_P]) & 0xffffu) | ((f32tof16(r.halves[REG_HALF_V_P]) & 0xffffu) << 16);
    dst[texel] = p;
}

#endif // REDEFINITION_I1_REGIME_INCLUDED
