using System;
using ReDefinition.Atmospheres.Skeleton;

namespace ReDefinition.Atmospheres.Moisture
{
    // THE SKELETON ON THE GPU: one catalogue snapshot packed into one SLOT of float4 records (P19; PRE-P18 "P19 needs from P18 an HLSL twin
    // of the skeleton WIND (not of the cloud slabs) with per-texel culling of templates"). The GPU twin evaluates the skeleton's balanced
    // flow at the four wind heights AND its w terms (the moisture sink needs the lift; P2 4.0 point 2), from the parameters below; the
    // template FRAMES and their slabs are evaluated, never stamped (D-FIELD-1: w and wind only, nothing is drawn).
    // Layout (float4 units; the HLSL RdfSkeleton.cginc reads the same offsets, RDF_* defines; P19's test compares them):
    //   header 10 float4: (declLag, nTemplates, nHighs, nTcs) (nMcs, -, -, -) then the 13 belt-wave phases (rad, reduced in double) in floats
    //   8-20; the mass balance per level m and meridional cell j (Skeleton.Balance, D-P18-2) in floats 24 + 4 m + j (float4 6 + m);
    //   template and TC centres are unit vectors (P16 frame) in their first three floats
    //   templates  TemplateCap x 11 float4 (CycloneTemplate fields of Evaluate / Pressure, full classes; the warp-tier spiral is not packed)
    //   highs      HighCap x 2 float4
    //   TCs        TcCap x 4 float4
    //   MCS        McsCap x 3 float4
    // A snapshot with more systems than a cap is an error (Overflow), never silently truncated in a verdict run.
    internal static class RdfPackLayout
    {
        // SubRFloat: the subtropical renormalisation R_j per cell (GEN-1 item 1) in header floats 36-39; a high's R_h in its float 7
        internal const int SubRFloat = 36;
        // a template's own compensation (GENERATOR-DESIGN 5.1 (C), CycloneTemplates.SetCompensation): CompMid / CompHigh in its floats 40-41
        // (float4 10; the template stride grew from 10 to 11, the 0.6 mask guard's header float4 10 is gone, rev 7)
        internal const int CompFloat = 40;
        internal const int Header = 10, BalanceFloat = 24, BalanceLevelFloats = 4, TemplateStride = 11, HighStride = 2, TcStride = 4, McsStride = 3;
        internal const int TemplateCap = 48, HighCap = 32, TcCap = 8, McsCap = 128;
        internal const int TemplateBase = Header;
        internal const int HighBase = TemplateBase + TemplateCap * TemplateStride;
        internal const int TcBase = HighBase + HighCap * HighStride;
        internal const int McsBase = TcBase + TcCap * TcStride;
        internal const int SlotFloat4 = McsBase + McsCap * McsStride;
        internal const int SlotFloats = SlotFloat4 * 4;
        // slots on the GPU: lattice index mod SlotCount. G6: the window spans ~446 pack steps on EVERY body (reference-equivalent lattice), + 2
        // x 32 for two class-3 keyframe steps = ~510 (RdfSchedule.SlotNeed; Kerbin 510) (DESIGN-GPU-FIELD 7.1: 544)
        internal const int SlotCount = 544;
        internal const int Phases = 13;
        // the body constants (float4 count)
        internal const int BodyFloat4 = 8;

        internal static int SlotOf(long latticeIndex)
        {
            long s = latticeIndex % SlotCount;
            return (int)(s < 0 ? s + SlotCount : s);
        }
    }

    internal static class RdfPack
    {
        // Packs a snapshot into dst at float offset o (SlotFloats floats). Returns false on a capacity overflow (dst then holds the capped part).
        internal static bool PackSnapshot(SkeletonBody b, SkeletonSnapshot s, float[] dst, int o)
        {
            Array.Clear(dst, o, RdfPackLayout.SlotFloats);
            bool ok = true;
            int nT = 0, nH = 0, nC = 0, nM = 0;
            foreach (CycloneTemplate t in s.Templates)
            {
                if (!t.Valid) continue;
                if (nT >= RdfPackLayout.TemplateCap) { ok = false; continue; }
                PackTemplate(t, dst, o + (RdfPackLayout.TemplateBase + nT * RdfPackLayout.TemplateStride) * 4);
                nT++;
            }
            foreach (SkeletonSystem y in s.Systems)
            {
                switch (y.Kind)
                {
                    case SystemKind.SubtropicalHigh:
                    case SystemKind.MigratoryHigh:
                    {
                        if (nH >= RdfPackLayout.HighCap) { ok = false; break; }
                        int p = o + (RdfPackLayout.HighBase + nH * RdfPackLayout.HighStride) * 4;
                        dst[p + 0] = (float)y.LatRad;
                        dst[p + 1] = (float)y.LonRad;
                        dst[p + 2] = (float)y.AxisEastM;
                        dst[p + 3] = (float)y.AxisNorthM;
                        dst[p + 4] = (float)(y.PressurePa * y.Window);
                        dst[p + 5] = y.Kind == SystemKind.MigratoryHigh ? 1f : 0f;
                        dst[p + 6] = (float)y.Window;
                        // R_h: the migratory high's own renormalisation (Skeleton.Renormalise, GEN-1 item 1)
                        dst[p + 7] = (float)y.RenormR;
                        nH++;
                        break;
                    }
                    case SystemKind.TropicalCyclone:
                    {
                        if (nC >= RdfPackLayout.TcCap) { ok = false; break; }
                        int p = o + (RdfPackLayout.TcBase + nC * RdfPackLayout.TcStride) * 4;
                        TropicalCycloneState c = y.Tc;
                        // the centre as a unit vector (P16 frame; P19 round 2: system-relative geometry from dot / cross, no lat/lon differences)
                        dst[p + 0] = (float)(c.CosLatC * Math.Cos(c.LonC));
                        dst[p + 1] = (float)(c.CosLatC * Math.Sin(c.LonC));
                        dst[p + 2] = (float)c.SinLatC;
                        dst[p + 3] = 0f;
                        dst[p + 4] = c.Hs;
                        dst[p + 5] = (float)c.RmwE;
                        dst[p + 6] = (float)(c.DeficitE * c.W);
                        dst[p + 7] = (float)c.B;
                        dst[p + 8] = (float)c.W;
                        dst[p + 9] = c.Bands;
                        dst[p + 10] = (float)c.K;
                        dst[p + 11] = (float)c.Phi0;
                        dst[p + 12] = (float)b.BodyLength(c.OuterE);
                        dst[p + 13] = (float)c.RmwM;
                        dst[p + 14] = (float)c.ReachM;
                        dst[p + 15] = (float)Math.Abs(TropicalCyclones.CoriolisE(b.Ref, c.LatC));
                        nC++;
                        break;
                    }
                    case SystemKind.Mcs:
                    case SystemKind.SquallLine:
                    {
                        if (nM >= RdfPackLayout.McsCap) { ok = false; break; }
                        int p = o + (RdfPackLayout.McsBase + nM * RdfPackLayout.McsStride) * 4;
                        dst[p + 0] = (float)y.LatRad;
                        dst[p + 1] = (float)y.LonRad;
                        dst[p + 2] = (float)Math.Cos(y.AxisRad);
                        dst[p + 3] = (float)Math.Sin(y.AxisRad);
                        dst[p + 4] = (float)y.Aspect;
                        dst[p + 5] = (float)y.McsRadiusM;
                        dst[p + 6] = (float)(y.Strength * y.Window * b.Ref.WMcsE);
                        dst[p + 7] = y.Kind == SystemKind.SquallLine ? 1f : 0f;
                        dst[p + 8] = (float)y.MotionEast;
                        nM++;
                        break;
                    }
                }
            }
            dst[o + 0] = (float)s.DeclinationLag;
            dst[o + 1] = nT;
            dst[o + 2] = nH;
            dst[o + 3] = nC;
            dst[o + 4] = nM;
            // the mass balance per w level and meridional cell (Skeleton.Balance), body m/s
            if (s.WComp != null)
                for (int k = 0; k < 3; k++)
                    for (int j = 0; j < SkeletonLayout.BalanceCells; j++)
                        dst[o + RdfPackLayout.BalanceFloat + RdfPackLayout.BalanceLevelFloats * k + j] = (float)s.WComp[k * SkeletonLayout.BalanceCells + j];
            // the subtropical renormalisation per meridional cell (R_j, Skeleton.Renormalise, GEN-1 item 1), floats 36-39 (float4 9)
            if (s.SubR != null)
                for (int j = 0; j < SkeletonLayout.BalanceCells; j++) dst[o + RdfPackLayout.SubRFloat + j] = (float)s.SubR[j];
            for (int k = 0; k < RdfPackLayout.Phases; k++) dst[o + 8 + k] = (float)Belts.Phase(b, k, s.Ut);
            return ok;
        }

        // THE WARP TIER'S HEAD SPIRALS (P21; CycloneTemplate header "the stamped log-spiral arms and the dry spiral are kept ONLY for the warp
        // tier"): per packed template, in PackSnapshot's order and cap, one float4 (K, Phi0, PhiMax, 0) at dst[4 i]. A separate buffer, so the
        // slot layout of the full classes (RdfPackLayout) is unchanged. dst holds TemplateCap x 4 floats.
        internal const int TierHeadFloats = RdfPackLayout.TemplateCap * 4;

        internal static void PackTierHeads(SkeletonSnapshot s, float[] dst)
        {
            Array.Clear(dst, 0, TierHeadFloats);
            int nT = 0;
            foreach (CycloneTemplate t in s.Templates)
            {
                if (!t.Valid) continue;
                if (nT >= RdfPackLayout.TemplateCap) break;
                dst[4 * nT + 0] = (float)t.K;
                dst[4 * nT + 1] = (float)t.Phi0;
                dst[4 * nT + 2] = (float)t.PhiMax;
                nT++;
            }
        }

        private static void PackTemplate(in CycloneTemplate t, float[] d, int p)
        {
            // the triple point as a unit vector (P16 frame)
            d[p + 0] = (float)(t.CosLatT * Math.Cos(t.LonT));
            d[p + 1] = (float)(t.CosLatT * Math.Sin(t.LonT));
            d[p + 2] = (float)t.SinLatT;
            d[p + 3] = (float)t.Rot;
            d[p + 4] = (float)t.L;
            d[p + 5] = t.Hs;
            d[p + 6] = (t.ShapiroKeyser ? 1f : 0f) + (t.HeadOnly ? 2f : 0f);
            d[p + 7] = (float)t.CullCos;
            d[p + 8] = (float)CycloneTemplates.CullRho(t);
            d[p + 9] = (float)t.GM;
            d[p + 10] = (float)t.GO;
            d[p + 11] = (float)t.GD;
            d[p + 12] = (float)t.GF;
            d[p + 13] = (float)t.GB;
            d[p + 14] = (float)t.GS;
            d[p + 15] = (float)t.Amp;
            d[p + 16] = (float)t.PAmp;
            d[p + 17] = (float)t.Bk;
            d[p + 18] = (float)t.W;
            d[p + 19] = (float)t.ClipLat;
            d[p + 20] = (float)t.SinTc;
            d[p + 21] = (float)t.CosTc;
            d[p + 22] = (float)t.Kappa;
            d[p + 23] = (float)t.Lc;
            d[p + 24] = (float)t.Wc;
            d[p + 25] = (float)t.SinTw;
            d[p + 26] = (float)t.CosTw;
            d[p + 27] = (float)t.Ds;
            d[p + 28] = (float)t.C;
            d[p + 29] = (float)t.X0;
            d[p + 30] = (float)t.Lw;
            d[p + 31] = (float)t.Cx;
            d[p + 32] = (float)t.Cy;
            d[p + 33] = (float)t.Rh;
            d[p + 34] = (float)t.DsAx;
            d[p + 35] = (float)t.DsAy;
            d[p + 36] = (float)t.Omega;
            d[p + 37] = (float)t.WsMean;
            // the envelope pair's per-template constants (CycloneTemplates.SetEnvelope, D-P18-2)
            d[p + 38] = (float)t.EnvAmp;
            d[p + 39] = (float)t.EnvRing;
            // the template's own compensation (GENERATOR-DESIGN 5.1 (C)), m/s ref per unit CompShape
            d[p + RdfPackLayout.CompFloat] = (float)t.CompMid;
            d[p + RdfPackLayout.CompFloat + 1] = (float)t.CompHigh;
        }

        // The body constants (BodyFloat4 float4 = 32 floats); the HLSL reads them as _RdfBody[8].
        internal static float[] Body(SkeletonBody b)
        {
            var c = new float[RdfPackLayout.BodyFloat4 * 4];
            var steer = new ClimatologicalSteering(b);
            double e0, n0;
            c[0] = (float)b.RadiusM;
            c[1] = (float)b.Sh;
            c[2] = (float)b.Sv;
            c[3] = (float)b.St;
            c[4] = (float)b.SpeedFactor;
            c[5] = (float)b.WFactor;
            c[6] = (float)b.MinWidthM;
            c[7] = (float)b.MinWidthL2M;
            c[8] = (float)b.SkeletonTexelM;
            c[9] = (float)Belts.HighSemiAxisM(b);
            c[10] = (float)b.Ref.OmegaE;
            // flags: 1 water, 2 h_eff, 4 ocean without raster, 8 the east-basin dSST raster (GEN-1 item 3; only the regime passes read it)
            c[11] = (b.Water != null ? 1f : 0f) + (b.HEff != null ? 2f : 0f) + (b.OceanWithoutRaster ? 4f : 0f) + (b.Dsst != null ? 8f : 0f);
            for (int k = 0; k < 6; k++) c[12 + k] = (float)b.HighLongitudes[k];
            // the steering's parts (the trade speed recovered from ClimatologicalSteering's own function at the equator, where it is -trade)
            steer.AtLatitude(0.0, out e0, out n0);
            c[18] = (float)steer.PatternOmega;
            c[19] = (float)(-e0);
            c[20] = (float)steer.PoleDriftMs;
            c[21] = (float)b.BodySpeed(b.Ref.TropicDriftE);
            c[22] = (float)(b.Ref.WHeightRefM(0) / b.Ref.TroposphereE);
            c[23] = (float)(b.Ref.WHeightRefM(1) / b.Ref.TroposphereE);
            c[24] = (float)(b.Ref.WHeightRefM(2) / b.Ref.TroposphereE);
            c[25] = (float)b.Lattice.PackSeconds;
            c[26] = (float)RdfReference.MidWindShare;
            c[27] = (float)(RdfReference.EvapTauE / b.St);
            // the post-frontal ridge's share (CycloneTemplates.PostFrontalRidgeShare: 1 product, 0 the test-only ridge fallback of 5.1 (D))
            c[28] = (float)CycloneTemplates.PostFrontalRidgeShare;
            return c;
        }
    }

    // FLOAT MATH in the shader's operations (Math in double, rounded to float per operation; the GPU's intrinsics differ by a few ulp; the
    // arcs are the kernel's own function, Atan2)
    internal static class Fm
    {
        internal const float Pi = 3.14159265f, TwoPi = 6.28318531f, HalfPi = 1.57079633f, Deg = Pi / 180f;
        internal static float Sin(float x) { return (float)Math.Sin(x); }
        internal static float Cos(float x) { return (float)Math.Cos(x); }
        internal static float Exp(float x) { return (float)Math.Exp(x); }
        internal static float Sqrt(float x) { return (float)Math.Sqrt(x); }
        // THE KERNEL'S ARC (RdfSkeleton.cginc RdfAtan01 / RdfAtan2, RDF-COST-PARITY-ANALYSIS C.6 point 2): the same float operations in the
        // same order (fxc's own atan2 is a low-order polynomial, 1.2e-5 rad; this one is near float precision). Every arc of the float twin
        // goes through it.
        internal static float Atan01(float t)
        {
            bool big = t > 0.414213562f;
            float x = big ? (t - 1f) / (t + 1f) : t;
            float z = x * x;
            float y = (((0.0805374449538f * z - 0.138776856032f) * z + 0.199777106478f) * z - 0.333329491539f) * z * x + x;
            return big ? y + 0.785398163f : y;
        }

        internal static float Atan2(float y, float x)
        {
            float ax = Abs(x), ay = Abs(y);
            float mx = Max(ax, ay), mn = Min(ax, ay);
            float r = Atan01(mx > 0f ? mn / mx : 0f);
            if (ay > ax) r = HalfPi - r;
            if (x < 0f) r = Pi - r;
            return y < 0f ? -r : r;
        }
        internal static float Pow(float x, float y) { return (float)Math.Pow(x, y); }
        internal static float Floor(float x) { return (float)Math.Floor(x); }
        internal static float Abs(float x) { return x < 0f ? -x : x; }
        internal static float Min(float a, float b) { return a < b ? a : b; }
        internal static float Max(float a, float b) { return a > b ? a : b; }
        internal static float Clamp(float x, float a, float b) { return x < a ? a : (x > b ? b : x); }
        internal static float Tanh(float x)
        {
            if (x > 20f) return 1f;
            if (x < -20f) return -1f;
            return 1f - 2f / (Exp(2f * x) + 1f);
        }
        internal static float SmoothStep(float a, float b, float x)
        {
            float t = Clamp((x - a) / (b - a), 0f, 1f);
            return t * t * (3f - 2f * t);
        }
        internal static float WrapPi(float x) { return x - TwoPi * Floor((x + Pi) / TwoPi); }
    }
}
