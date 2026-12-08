using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ReDefinition.Atmospheres.CloudRender;
using ReDefinition.Atmospheres.DensityField;
using ReDefinition.Atmospheres.Sites;

namespace ReDefinition.Tests.Atmospheres.DensityField
{
    // FS12 CPU-TWIN PICTURES (S0-PLAN FS12; no GPU run). Fs11Explore's product loop (FieldRayMarch with the scene's STBN slice, Halton
    // jitter, settings and the CPU light) over crops of the scene's 1920 x 1080 view, with the near tap's law as a switch (TapLaw) and the
    // first computed J's terms per pixel: <tag>.tauN.f32 (the near tap's optical depth), <tag>.up.f32 (the cascade's up(q)), beside
    // Fs11Explore's alpha / lum / disp / lvl / tau1 / z1 / spp / cap. Needs FS12_OUT (a folder); without it the tests return inconclusive.
    [TestClass]
    public class Fs12Explore
    {
        // The near tap's law in the CPU light: Built = FieldLight.SunTau as built; Off = no near tap (q still p + l ln); OnePointFs11 = the
        // FS11 one-point box tap (the before state); Fine = the reference: the path [0, ln] in 16 equal parts, each a point query at w_F with
        // the pixel's coverage law (FarWeight(w_F)).
        internal enum TapLaw
        {
            Built,
            Off,
            OnePointFs11,
            Fine,
            // candidates (1): TwoPoint = two queries at ln / 2 -+ (ln - 12) / 4, each the half excess box and slab, the mean c and c k into
            // FS11's law; Proj = the one query, its area part beta(w_tap) c by the march's within-step projection over the body's chord along
            // l (CoverageMarch.ProjectedCover / StepDepth), the rest (1 - beta(w_tap)) c by mean extinction; ProjNoSlab = Proj without the
            // vertical extent
            TwoPoint,
            Proj,
            ProjNoSlab,
            // NearBox = the one box query (FS11's footprint and vertical extent) with the dome's far weight set to the tap law's beta_tap
            // (FarWeightOverride; the box excess read on the NEAR body, the 3D dome blurred by the box, instead of the relief-less far
            // section share), FS11's law; NearBoxNoSlab the same without the vertical extent
            NearBox,
            NearBoxNoSlab,
            // NearSeg = NearBox's query; its law: the path as ln / Ln0 segments of the c0 tap's law (the pixel's FarWeight(w_F) coverage
            // part per 12 m segment, the rest mean extinction) on the box's c (the fine reference's law on the box mean)
            NearSeg,
            // SegF = NearSeg's law with the query blended at the pixel's own FarWeight(w_F) (area part on the far share, density part on the
            // near dome, as the law splits them)
            SegF,
            // review (A): the FS12-first law (beta_tap query, segment law) with the tap's vertical extent 0
            SegNoSlab,
            // review (B): n point queries at w_F (the field's own blend, no slab) along the excess path, at ln / 2 + (i - (n - 1) / 2) (ln -
            // 12 m) / n (all at ln / 2 for ln <= 12 m: the c0 tap exactly), their mean c and mean c k into the segment law
            Multi3,
            Multi4,
            // the same points, each standing for ln / n with its own segment law, the optical depths summed
            MultiSum3,
            MultiSum4,
            FS12First,
        }

        internal static float TauMulti(DensityFieldSlice f, FieldLightVolume v, float x, float y, float z, float wF, float ln, float betaF, int n)
        {
            float ex = Math.Max(ln - FieldLight.NearVoxels * FieldLightVolume.VoxelM0, 0f);
            if (!(ex > 0f)) n = 1;
            float cs = 0f, cks = 0f, sum = 0f;
            for (int i = 0; i < n; i++)
            {
                float s = 0.5f * ln + (i - 0.5f * (n - 1)) * ex / n, k, ch;
                float c = TapQuery(f, x + v.LightX * s, y + v.LightY * s, z + v.LightZ * s, wF, 0f, v.LightX, v.LightY, v.LightZ, out k, out ch);
                cs += c / n;
                cks += c * k / n;
                sum += TauSeg(c, k, ln / n, betaF);
            }
            if (Law == TapLaw.MultiSum3 || Law == TapLaw.MultiSum4) return sum;
            return TauSeg(cs, cs > 0f ? cks / cs : 0f, ln, betaF);
        }

        // The NearSeg law: tau = (1 - b) c k ln - (ln / s) ln((1 - b c) + b c exp(-k s)), s = min(ln, Ln0), b = FarWeight(w_F).
        internal static float TauSeg(float c, float k, float ln, float betaF)
        {
            float cc = Math.Max(0f, Math.Min(1f, c)), b = Math.Max(0f, Math.Min(1f, betaF)), kk = Math.Max(k, 0f);
            float s = Math.Min(ln, FieldLight.NearVoxels * FieldLightVolume.VoxelM0);
            if (!(s > 0f)) return 0f;
            float ca = b * cc;
            float t = (1f - ca) + ca * (float)Math.Exp(-kk * s);
            return (1f - b) * cc * kk * ln - ln / s * (float)Math.Log(Math.Max(t, 1e-30f));
        }

        // The Proj candidate's optical depth for one query result (c, k) and the body's chord L along l.
        internal static float TauProj(float c, float k, float ln, float betaTap, float chordM)
        {
            float cc = Math.Max(0f, Math.Min(1f, c)), b = Math.Max(0f, Math.Min(1f, betaTap)), kk = Math.Max(k, 0f);
            float ca = b * cc;
            float ci = ReDefinition.Atmospheres.MarchLibrary.CoverageMarch.ProjectedCover(ca, ln, chordM);
            float d = ReDefinition.Atmospheres.MarchLibrary.CoverageMarch.StepDepth(ca, ci, kk, ln, chordM);
            float t = (1f - ci) + ci * (float)Math.Exp(-d);
            return (1f - b) * cc * kk * ln - (float)Math.Log(Math.Max(t, 1e-30f));
        }

        // One tap query (c, k, the body chord along l) at a chart point for the footprint w and vertical extent stepV.
        internal static float TapQuery(DensityFieldSlice f, float x, float y, float z, float w, float stepV, float lx, float ly, float lz, out float k, out float chordM)
        {
            TapCalls++;
            float clear;
            ReDefinition.Atmospheres.MarchLibrary.CoverageSample s = f.Sample(x, y, z, w, stepV, 0f, 0f, 1f, 0f, out clear);
            float e = s.CVol * s.K;
            chordM = s.CVol > 0f ? DensityFieldSlice.BodyChordM(f.BodyWidthM, f.BodyHeightM, lx, ly, lz) : 1e9f;
            if (e != e)
            {
                k = 0f;
                return 0f;
            }
            k = s.K;
            return s.CVol;
        }

        internal static float TauNearCandidate(DensityFieldSlice f, FieldLightVolume v, float x, float y, float z, float wF, float ln, float betaF, float scale)
        {
            float lx = v.LightX, ly = v.LightY, lz = v.LightZ;
            if (Law == TapLaw.TwoPoint)
            {
                float ex = Math.Max(ln - FieldLight.NearVoxels * FieldLightVolume.VoxelM0, 0f);
                float wTap = Math.Max(wF, 0.25f * ex), stepV = 0.5f * ex * Math.Abs(lz);
                float cs = 0f, cks = 0f;
                for (int i = 0; i < 2; i++)
                {
                    float s = 0.5f * ln + (i == 0 ? -0.25f : 0.25f) * ex, k, ch;
                    float c = TapQuery(f, x + lx * s, y + ly * s, z + lz * s, wTap, stepV, lx, ly, lz, out k, out ch);
                    cs += 0.5f * c;
                    cks += 0.5f * c * k;
                }
                return FieldLight.NearTau(cs, cs > 0f ? cks / cs : 0f, ln, FieldLight.TapBeta(betaF, wF, wTap));
            }
            if (Law == TapLaw.Multi3 || Law == TapLaw.Multi4 || Law == TapLaw.MultiSum3 || Law == TapLaw.MultiSum4)
                return TauMulti(f, v, x, y, z, wF, ln, betaF, Law == TapLaw.Multi3 || Law == TapLaw.MultiSum3 ? 3 : 4);
            if (Law == TapLaw.NearSeg || Law == TapLaw.SegF || Law == TapLaw.SegNoSlab || Law == TapLaw.FS12First)
            {
                float wTap = FieldLight.TapFootprintM(wF, ln), k, ch;
                float betaTap = Law == TapLaw.SegF ? betaF : FieldLight.TapBeta(betaF, wF, wTap);
                float stepV = Law == TapLaw.SegNoSlab ? 0f : FieldLight.TapStepVM(ln, lz);
                float keep = f.FarWeightOverride;
                f.FarWeightOverride = betaTap;
                float c;
                try
                {
                    c = TapQuery(f, x + lx * 0.5f * ln, y + ly * 0.5f * ln, z + lz * 0.5f * ln, wTap, stepV, lx, ly, lz, out k, out ch);
                }
                finally
                {
                    f.FarWeightOverride = keep;
                }
                return TauSeg(c, k, ln, betaF);
            }
            if (Law == TapLaw.NearBox || Law == TapLaw.NearBoxNoSlab)
            {
                float wTap = FieldLight.TapFootprintM(wF, ln), k, ch;
                float stepV = Law == TapLaw.NearBoxNoSlab ? 0f : FieldLight.TapStepVM(ln, lz);
                float betaTap = FieldLight.TapBeta(betaF, wF, wTap);
                float keep = f.FarWeightOverride;
                f.FarWeightOverride = betaTap;
                float c;
                try
                {
                    c = TapQuery(f, x + lx * 0.5f * ln, y + ly * 0.5f * ln, z + lz * 0.5f * ln, wTap, stepV, lx, ly, lz, out k, out ch);
                }
                finally
                {
                    f.FarWeightOverride = keep;
                }
                return FieldLight.NearTau(c, k, ln, betaTap);
            }
            {
                float wTap = FieldLight.TapFootprintM(wF, ln), k, ch;
                float stepV = Law == TapLaw.ProjNoSlab ? 0f : FieldLight.TapStepVM(ln, lz);
                float c = TapQuery(f, x + lx * 0.5f * ln, y + ly * 0.5f * ln, z + lz * 0.5f * ln, wTap, stepV, lx, ly, lz, out k, out ch);
                return TauProj(c, k, ln, DensityFieldSlice.FarWeight(wTap, scale), ch);
            }
        }

        internal static TapLaw Law = TapLaw.Built;
        // FS13: the s_v of the layer poses (FieldSlicePoses.LayerPoseHeightM) for fields of another sheet; NaN = the product's
        internal static double PoseSv = double.NaN;
        // (5b) the J reuse rule of the renders (FieldRayMarch.Rule: reuse within max(ReuseM, ReuseFoot w_F)) and the computed J of the last render
        internal static float ReuseM = FieldLight.ReuseM, ReuseFoot = 2f;
        // FS17 (3) measurement: > 0 checks every clear skip's span at this spacing (FieldRayMarch.Rule.CheckSkipStepM)
        internal static float CheckSkipStepM;
        internal static long LightCalls, TapCalls;

        internal static string Out
        {
            get
            {
                string o = Environment.GetEnvironmentVariable("FS12_OUT");
                if (string.IsNullOrEmpty(o)) Assert.Inconclusive("FS12_OUT not set");
                Directory.CreateDirectory(o);
                return o;
            }
        }

        // The FS11 one-point tap (FS11 review state: box max(w_F, (ln - 12) / 2), vertical extent (ln - 12) |l_z|, beta_tap, c k ln excess).
        internal static float TauNearFs11(FieldLight.Cover cover, FieldLightVolume v, float x, float y, float z, float wF, float ln, float betaF)
        {
            float k, beta;
            float wTap = FieldLight.TapFootprintM(wF, ln);
            float c = cover(x + v.LightX * 0.5f * ln, y + v.LightY * 0.5f * ln, z + v.LightZ * 0.5f * ln, wTap, FieldLight.TapStepVM(ln, v.LightZ), out k, out beta);
            return FieldLight.NearTau(c, k, ln, FieldLight.TapBeta(betaF, wF, wTap));
        }

        // The fine reference of the near tap's optical depth: 16 point queries at w_F along [0, ln], the pixel's law per part.
        internal static float TauNearFine(FieldLight.Cover cover, FieldLightVolume v, float x, float y, float z, float wF, float ln, float betaF)
        {
            const int n = 16;
            float tau = 0f, dl = ln / n;
            for (int i = 0; i < n; i++)
            {
                float s = (i + 0.5f) * dl, k, beta;
                float c = cover(x + v.LightX * s, y + v.LightY * s, z + v.LightZ * s, wF, 0f, out k, out beta);
                tau += FieldLight.NearTau(c, k, dl, betaF);
            }
            return tau;
        }

        // The CPU light J (grey) with the volume about (cx, cy) and the scene's sun; first: [0] level, [1] tau_s, [2] z, [3] tau_near, [4]
        // up(q) of the pixel's first computed J (set where [0] < 0).
        internal static Func<float, float, float, float, float, float, float, float> Light(DensityFieldSlice f, float cx, float cy, float[] first,
            float camX = float.NaN, float camY = float.NaN)
        {
            float sx, sy, sz;
            FieldSlicePoses.SunLocal(out sx, out sy, out sz);
            float zb, zt;
            FieldLightVolume.ShellRange(f, out zb, out zt);
            var v = new FieldLightVolume(cx, cy, zb, zt, sx, sy, sz);
            LastVolume = v;
            if (!float.IsNaN(camX))
            {
                v.CameraX = camX;
                v.CameraY = camY;
            }
            FieldLight.Extinction ext = FieldLight.FieldExtinction(f);
            FieldLight.Cover fillCover = FieldLight.FieldCover(f);
            var memo = new Dictionary<long, float[]>();
            Func<int, int, int, int, float[]> stored = (c, i, j, k) =>
            {
                long key = (((long)c * FieldLightVolume.GridN + i) * FieldLightVolume.GridN + j) * FieldLightVolume.GridNz + k;
                float[] val;
                if (!memo.TryGetValue(key, out val))
                {
                    // FS13 (b): the product's triple (Encode(up), Encode(down), union cover)
                    val = v.FillStored(c, i, j, k, fillCover);
                    memo[key] = val;
                }
                return val;
            };
            LastStored = stored;
            FieldLight.Cover cover = FieldLight.FieldCover(f);
            float scale = FieldLight.CoverScaleM(f);
            return (x, y, z, wF, vx, vy, vz) =>
            {
                LightCalls++;
                float tauC, level, tauS, tauN = 0f, up = 0f;
                int taps, fetches;
                if (Law == TapLaw.Built)
                {
                    tauS = FieldLight.SunTau(v, stored, cover, x, y, z, wF, scale, out tauC, out taps, out fetches, out level);
                    // the terms of the built law: the cascade part alone (tau_s - its near part)
                    float ln = FieldLight.NearLength(v, x, y, z, wF);
                    float qx = x + v.LightX * ln, qy = y + v.LightY * ln, qz = z + v.LightZ * ln, down;
                    v.Read(qx, qy, qz, v.Level(qx, qy, wF), stored, out up, out down, out fetches);
                    tauN = tauS - up;
                    // FS14 (C): the FS12 chord (the footprint-mean column, no union division) for the far-albedo separation
                    if (UnionChordOff) tauC = up + down;
                    // FS15 R4 (1) MEASUREMENT: the volume's read replaced by the fill's own marches AT q (no voxel grid, same footprint)
                    if (LvDirect)
                    {
                        float du, dd, dn;
                        v.DirectTau(fillCover, qx, qy, qz, FieldLightVolume.VoxelAt(level), out du, out dd, out dn);
                        if (qz >= v.ZTopM) du = 0f;
                        tauS = tauN + du;
                        tauC = FieldLight.InCloudChord(du + dd, dn);
                        up = du;
                    }
                }
                else
                {
                    float ln = FieldLight.NearLength(v, x, y, z, wF);
                    float betaF = DensityFieldSlice.FarWeight(wF, scale);
                    if (ln > 0f)
                    {
                        if (Law == TapLaw.OnePointFs11) tauN = TauNearFs11(cover, v, x, y, z, wF, ln, betaF);
                        else if (Law == TapLaw.Fine) tauN = TauNearFine(cover, v, x, y, z, wF, ln, betaF);
                        else if (Law != TapLaw.Off) tauN = TauNearCandidate(f, v, x, y, z, wF, ln, betaF, scale);
                    }
                    float qx = x + v.LightX * ln, qy = y + v.LightY * ln, qz = z + v.LightZ * ln, down;
                    level = v.Level(qx, qy, wF);
                    float union;
                    v.Read(qx, qy, qz, level, stored, out up, out down, out union, out fetches);
                    tauS = tauN + up;
                    tauC = FieldLight.InCloudChord(up + down, union);
                }
                if (first != null && first[0] < 0f)
                {
                    first[0] = level;
                    first[1] = tauS;
                    first[2] = z;
                    first[3] = tauN;
                    first[4] = up;
                }
                float sun, sky;
                FieldLight.Sources(vx * sx + vy * sy + vz * sz, tauS, tauC, v.LightZ, sz, -vz, out sun, out sky);
                if (JTrace != null) JTrace(new[] { x, y, z, tauS, tauN, up, level, SunGain * sun });
                return SunGain * sun + SkyGain * sky;
            };
        }

        // FS14 (C) far-albedo separation: the scene's sun and sky weights (3.0473 = pi x 0.97, 0.30) and the union chord switch.
        internal static float SunGain = 3.0473f, SkyGain = 0.30f;
        // MEASUREMENT (FS15 (3)): every J call's (x, y, z, tau_s, tau_near, up, level, sun term) (null = off)
        internal static Action<float[]> JTrace;
        // MEASUREMENT (FS15 R4 (1)): the last Light()'s volume and its stored-texel function
        internal static FieldLightVolume LastVolume;
        internal static bool LvDirect = Environment.GetEnvironmentVariable("FS15_LVDIRECT") == "1";
        internal static Func<int, int, int, int, float[]> LastStored;
        internal static bool UnionChordOff;

        // The light volume's centre for the next renders (chart m); NaN = the camera's own chart point (FieldScene.LayLight's rule).
        internal static float LightCx = float.NaN, LightCy = float.NaN;
        // true: FieldLightVolume.LayCentre (FS12 (3), the product rule); false: the camera's chart point (FS11, the before pictures)
        internal static bool UseLayCentre = true;

        // Fs11Explore.Render with this file's light (Law) and the tau_near / up term pictures. ss > 1: the SUPERSAMPLED REFERENCE: the view
        // rendered at ss x the scene's resolution (ss x ss rays per pixel at a footprint of 1 / ss, one STBN slice per frame at the sub-pixel)
        // and box-averaged into the scene's pixel: the pixel's true area mean of the same field, no sub-pixel content left to alias.
        internal static double Render(string tag, DensityFieldSlice f, string view, int x0, int y0, int w, int h, int frames, bool light = true, int ss = 1)
        {
            var first = new float[5];
            int n = w * h;
            var lvl = new float[n];
            var tauFirst = new float[n];
            var zFirst = new float[n];
            var tauN = new float[n];
            var upQ = new float[n];
            var watch = Stopwatch.StartNew();
            OccupiedRegion region = Fs11Explore.Region(f);
            MarchCamera c0 = cameraOverride ?? (double.IsNaN(PoseSv) ? FieldSlicePoses.Pose(view, region.TopM) : FieldSlicePoses.Pose(view, region.TopM, PoseSv));
            MarchCamera cam = new MarchCamera(c0.Position, c0.Forward, c0.Up, S0MarchPoses.FovYDeg, Fs11Explore.W * ss, Fs11Explore.H * ss);
            PlaceFrame place = S0MarchPoses.Place;
            MarchConstants k = MarchConstants.Build(cam, Fs11Explore.DisplayH * ss, place, region, Fs11Explore.Settings(), f.OverlapLengthM, 0);
            float wgt = 1f / (frames * ss * ss);
            float slope0 = f.ClearFootSlope;
            f.ClearFootSlope = FieldRayMarch.Footprint(k, 1f);
            var rule = new FieldRayMarch.Rule { ReuseM = ReuseM, ReuseFoot = ReuseFoot, CheckSkipStepM = CheckSkipStepM };
            var counts = new FieldRayMarch.Counts();
            long early0 = f.EarlyOuts;
            LightCalls = 0;
            TapCalls = 0;
            long tapQ0 = FieldLight.TapQueries;
            var a = new float[n];
            var l = new float[n];
            var dsp = new float[n];
            var sppPx = new float[n];
            try
            {
                for (int s = 0; s < frames; s++)
                {
                    float jx = Halton(s + 1, 2) - 0.5f, jy = Halton(s + 1, 3) - 0.5f;
                    if (light)
                    {
                        double cxd, cyd, czd;
                        place.Chart(cam.Position, out cxd, out cyd, out czd);
                        float camX = (float)cxd, camY = (float)cyd;
                        if (!float.IsNaN(LightCx))
                        {
                            cxd = LightCx;
                            cyd = LightCy;
                        }
                        else if (UseLayCentre)
                        {
                            float zb, zt, lcx, lcy;
                            FieldLightVolume.ShellRange(f, out zb, out zt);
                            FieldLightVolume.LayCentre(c0, place, zt, 0.5f * (zb + zt), out lcx, out lcy);
                            cxd = lcx;
                            cyd = lcy;
                        }
                        rule.LightJ = Light(f, (float)cxd, (float)cyd, first, camX, camY);
                    }
                    if (ss > 1)
                    {
                        // sub-pixel offsets on the ss x ss grid (the reference), no frame jitter
                        jx = 0f;
                        jy = 0f;
                    }
                    for (int r = 0; r < h * ss; r++)
                    {
                        int py = Fs11Explore.H * ss - 1 - (y0 * ss + r);
                        for (int c = 0; c < w * ss; c++)
                        {
                            int px = x0 * ss + c;
                            float xi = Fs11Explore.Stbn.At(px, py, s);
                            float lum;
                            long n0 = counts.Samples;
                            first[0] = -1f;
                            first[1] = first[2] = first[3] = first[4] = 0f;
                            float al = FieldRayMarch.Pixel(f, cam, place, k, px + jx, py + jy, xi, rule, counts, out lum);
                            int i = (r / ss) * w + c / ss;
                            lvl[i] += first[0] * wgt;
                            tauFirst[i] += first[1] * wgt;
                            zFirst[i] += first[2] * wgt;
                            tauN[i] += first[3] * wgt;
                            upQ[i] += first[4] * wgt;
                            sppPx[i] += (counts.Samples - n0) * wgt;
                            a[i] += al * wgt;
                            l[i] += lum * wgt;
                            dsp[i] += (al > 1e-6f ? al * (float)Math.Pow(Math.Max(lum / al, 0f), 1.0 / 2.2) : 0f) * wgt;
                        }
                    }
                }
            }
            finally
            {
                f.ClearFootSlope = slope0;
            }
            string o = Out;
            Fs11Explore.Write(Path.Combine(o, tag + ".alpha.f32"), a);
            Fs11Explore.Write(Path.Combine(o, tag + ".lum.f32"), l);
            Fs11Explore.Write(Path.Combine(o, tag + ".disp.f32"), dsp);
            Fs11Explore.Write(Path.Combine(o, tag + ".spp.f32"), sppPx);
            Fs11Explore.Write(Path.Combine(o, tag + ".lvl.f32"), lvl);
            Fs11Explore.Write(Path.Combine(o, tag + ".tau1.f32"), tauFirst);
            Fs11Explore.Write(Path.Combine(o, tag + ".z1.f32"), zFirst);
            Fs11Explore.Write(Path.Combine(o, tag + ".tauN.f32"), tauN);
            Fs11Explore.Write(Path.Combine(o, tag + ".up.f32"), upQ);
            double spr = counts.Samples / (double)Math.Max(counts.MarchedRays, 1);
            File.WriteAllText(Path.Combine(o, tag + ".txt"), string.Format(CultureInfo.InvariantCulture,
                "{0} {1} frames {2} view {3} crop {4} {5} law {6} samples_per_ray {7:0.00} j_per_ray {9:0.00} taps_per_j {12:0.000} reuse {10} {11} s {8:0.0}\n", w, h, frames, view, x0, y0,
                Law, spr, watch.Elapsed.TotalSeconds, LightCalls / (double)Math.Max(counts.MarchedRays, 1), ReuseM, ReuseFoot,
                (TapCalls + FieldLight.TapQueries - tapQ0) / (double)Math.Max(LightCalls, 1))
                + string.Format(CultureInfo.InvariantCulture, "early_outs {3} skip_checks {0} skip_violations {1} skip_steps {2}\n",
                    counts.SkipChecks, counts.SkipViolations, counts.SkipSteps, f.EarlyOuts - early0));
            Console.WriteLine(tag + ": " + w + " x " + h + " x " + frames + " frames, law " + Law + ", samples / ray " +
                              spr.ToString("0.00", CultureInfo.InvariantCulture) + ", " + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s");
            return spr;
        }

        private static float Halton(int i, int b)
        {
            float fr = 1f, r = 0f;
            while (i > 0)
            {
                fr /= b;
                r += fr * (i % b);
                i /= b;
            }
            return r;
        }

        private static void WithLaw(TapLaw law, Action a)
        {
            TapLaw keep = Law;
            Law = law;
            try
            {
                a();
            }
            finally
            {
                Law = keep;
            }
        }

        // (1) fan streaks: ground_up_high and ground_up at the FS11 horizon crop (600, 860) 480 x 220 and the lower-left GPU region
        // (300, 640) 480 x 300, the near tap's law as built (FS11 state), off and the fine reference.
        [TestMethod, TestCategory("Explore")]
        public void ExploreFanStreakCause()
        {
            DensityFieldSlice p = DensityFieldSliceTests.Field;
            foreach (TapLaw law in new[] { TapLaw.Built, TapLaw.Off, TapLaw.Fine })
                WithLaw(law, () =>
                {
                    Render("f1_high_" + law, p, "ground_up_high", 360, 780, 480, 300, 1);
                });
        }

        // (2) far mottle / dither: the product's 16-frame mean against the supersampled reference (4 x 4 rays per pixel at a quarter of the
        // footprint, box mean) at orbit_nadir (FS11's crop), flight_20km (the middle distance), orbit_slant and limb (the stipple). A structure
        // in both is resolved content of the field at the pixel; one only in the product is a filter error.
        [TestMethod, TestCategory("Explore")]
        public void ExploreFarContentAgainstReference()
        {
            DensityFieldSlice p = DensityFieldSliceTests.Field;
            var crops = new[]
            {
                new { V = "orbit_nadir", X = 300, Y = 120, W = 160, H = 160 }, new { V = "flight_20km", X = 800, Y = 560, W = 240, H = 160 },
                new { V = "orbit_slant", X = 400, Y = 700, W = 240, H = 160 }, new { V = "limb", X = 700, Y = 520, W = 240, H = 120 },
            };
            foreach (var c in crops)
            {
                Render("f2_" + c.V + "_single", p, c.V, c.X, c.Y, c.W, c.H, 1);
                Render("f2_" + c.V + "_mean16", p, c.V, c.X, c.Y, c.W, c.H, 16);
                Render("f2_" + c.V + "_ref4", p, c.V, c.X, c.Y, c.W, c.H, 1, true, 4);
            }
        }

        // (3) the squared cu_high patch at orbit_slant: the GPU crop (880, 430) 260 x 150 with the light volume about the camera's chart point
        // (FieldScene.LayLight) and about the view's target (20, 0) km; the alpha picture shows the form alone.
        [TestMethod, TestCategory("Explore")]
        public void ExploreSlantPatch()
        {
            DensityFieldSlice p = DensityFieldSliceTests.Field;
            try
            {
                UseLayCentre = false;
                Render("f3_slant_camcentre", p, "orbit_slant", 880, 430, 260, 150, 4);
                Render("f3_limb_camcentre", p, "limb", 700, 470, 560, 160, 4);
                LightCx = 20000f;
                LightCy = 0f;
                Render("f3_slant_targetcentre", p, "orbit_slant", 880, 430, 260, 150, 4);
                LightCx = LightCy = float.NaN;
                UseLayCentre = true;
                Render("f3_slant_laymid", p, "orbit_slant", 880, 430, 260, 150, 4);
                Render("f3_limb_laymid", p, "limb", 700, 470, 560, 160, 4);
                // the whole slant frame at half size (every 2nd pixel's crop rows are not available: the 960 x 540 centre) before / after
                UseLayCentre = false;
                Render("f3_slant_full_before", p, "orbit_slant", 480, 270, 960, 540, 1);
                UseLayCentre = true;
                Render("f3_slant_full_after", p, "orbit_slant", 480, 270, 960, 540, 1);
            }
            finally
            {
                LightCx = LightCy = float.NaN;
                UseLayCentre = true;
            }
        }

        // (6) near_side: the first cloud along the view rays within RangeM of the camera (1 m steps, each point at the ray's pixel footprint,
        // the march's step 1 m), every `every`-th pixel of the 1920 x 1080 frame; returns the rays with cloud and the nearest distance.
        internal static int NearCloudRays(DensityFieldSlice f, MarchCamera cam, int every, float rangeM, out double nearest)
        {
            PlaceFrame place = S0MarchPoses.Place;
            int hits = 0;
            nearest = double.MaxValue;
            for (int py = every / 2; py < Fs11Explore.H; py += every)
                for (int px = every / 2; px < Fs11Explore.W; px += every)
                {
                    Double3 o = cam.Position, d = cam.Ray(px + 0.5, py + 0.5);
                    float vx = (float)Double3.Dot(d, place.East), vy = (float)Double3.Dot(d, place.North), vz = (float)Double3.Dot(d, place.Up);
                    for (double s = 1.0; s <= rangeM; s += 1.0)
                    {
                        double x, y, z;
                        place.Chart(o + d * s, out x, out y, out z);
                        float clr;
                        if (f.Sample((float)x, (float)y, (float)z, (float)(s * cam.FovYRad / Fs11Explore.H), 1f, vx, vy, vz, 0f, out clr).CVol > 0f)
                        {
                            hits++;
                            nearest = Math.Min(nearest, s);
                            break;
                        }
                    }
                }
            return hits;
        }

        internal static MarchCamera LocalCamera(double x, double y, double alt, double headingDeg, double pitchDeg)
        {
            PlaceFrame p = S0MarchPoses.Place;
            double lat, lon;
            StubPlace.FromLocal(x, y, out lat, out lon);
            var here = new PlaceFrame(lat, lon, p.RadiusM);
            double h = headingDeg * Math.PI / 180.0, e = pitchDeg * Math.PI / 180.0;
            Double3 fwd = (here.North * Math.Cos(h) + here.East * Math.Sin(h)) * Math.Cos(e) + here.Up * Math.Sin(e);
            return new MarchCamera(p.Point(lat, lon, alt), fwd, here.Up, S0MarchPoses.FovYDeg, Fs11Explore.W, Fs11Explore.H);
        }

        // (6) the near_side pose: the FS11 pose's check over the whole image (every 2nd pixel, 150 m), then the first position at the same height,
        // heading and pitch (x from 1.9 km west in 100 m steps; y 6 km, then +-200 .. 800 m) whose coarse check (every 16th pixel) and then the
        // whole-image check (every 2nd pixel) hold no cloud within 150 m.
        [TestMethod, TestCategory("Explore")]
        public void ExploreNearSidePose()
        {
            DensityFieldSlice f = DensityFieldSliceTests.Field;
            double nearest;
            int hits = NearCloudRays(f, Fs11Explore.Camera("near_side", Fs11Explore.Region(f).TopM), 2, 150f, out nearest);
            Console.WriteLine("near_side FS11 pose (1.9, 6) km: rays (every 2nd px) with cloud within 150 m " + hits + " of 518400, nearest " +
                              (hits > 0 ? nearest.ToString("0", CultureInfo.InvariantCulture) + " m" : "-"));
            foreach (double y in new[] { 6000.0, 5800.0, 6200.0, 5600.0, 6400.0, 5400.0, 6600.0, 5200.0, 6800.0 })
                for (double x = 1900.0; x >= -3000.0; x -= 100.0)
                {
                    MarchCamera cam = LocalCamera(x, y, 250.0, 90.0, 0.0);
                    if (NearCloudRays(f, cam, 16, 150f, out nearest) > 0) continue;
                    int full = NearCloudRays(f, cam, 2, 150f, out nearest);
                    Console.WriteLine("candidate (" + x + ", " + y + ") m: every 2nd px, rays with cloud within 150 m " + full);
                    if (full == 0)
                    {
                        int h200 = NearCloudRays(f, cam, 4, 300f, out nearest);
                        Console.WriteLine("near_side clear pose: (" + x + ", " + y + ") m, 250 m, heading 90, pitch 0; within 300 m (every 4th px): " + h200 +
                                          " rays, nearest " + (h200 > 0 ? nearest.ToString("0", CultureInfo.InvariantCulture) + " m" : "-"));
                        return;
                    }
                }
            Assert.Fail("no clear near_side pose found");
        }

        // (5b) the J reuse span: the reference (a new J at every lit sample: ReuseM 0, ReuseFoot 0) against reuse within max(m, 2 w_F) for
        // m = 4 (the product), 8, 16, 32 m, at the low_above foreground and mid rows and the ground_up overhead crop; the txt holds the
        // computed J per marched ray.
        [TestMethod, TestCategory("Explore")]
        public void ExploreReuseSpan()
        {
            DensityFieldSlice p = DensityFieldSliceTests.Field;
            var crops = new[]
            {
                new { T = "lowfg", V = "low_above", X = 720, Y = 700 }, new { T = "lowmid", V = "low_above", X = 720, Y = 150 },
                new { T = "gu", V = "ground_up", X = 900, Y = 100 },
            };
            var cfg = new[] { new { T = "ref", M = 0f, F = 0f }, new { T = "m4", M = 4f, F = 2f }, new { T = "m8", M = 8f, F = 2f },
                new { T = "m16", M = 16f, F = 2f }, new { T = "m32", M = 32f, F = 2f } };
            try
            {
                foreach (var c in crops)
                    foreach (var r in cfg)
                    {
                        ReuseM = r.M;
                        ReuseFoot = r.F;
                        Render("f5_" + c.T + "_" + r.T, p, c.V, c.X, c.Y, 480, 300, 1);
                    }
            }
            finally
            {
                ReuseM = FieldLight.ReuseM;
                ReuseFoot = 2f;
            }
        }

        private static DensityFieldSlice wv;

        // The W-v field (s_v 3.5, widths by the vertical scale; D9-FREEZE-1's second variant) on the same stub map and seeds, as FieldScene
        // builds it (DensityFieldSlice.Build(StubI1.Paint(sheet W-v, column))).
        internal static DensityFieldSlice WvField
        {
            get
            {
                if (wv == null)
                {
                    ReDefinition.Atmospheres.BodyParameters.ScaleSheet sheet = ReDefinition.Atmospheres.BodyParameters.ScaleSheet.ForHomeBody(600000.0,
                        21549.425183089825, true, true, 101.324996948242, ReDefinition.Atmospheres.BodyParameters.VerticalScaleVariant.WidthVerticalSv35);
                    double[] k =
                    {
                        240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                        305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
                    };
                    StubI1 stub = StubI1.Paint(sheet,
                        new ReDefinition.Atmospheres.BodyParameters.SurfaceTemperatureProfile(k).ColumnAt(StubPlace.LatitudeDeg));
                    wv = DensityFieldSlice.Build(stub);
                }
                return wv;
            }
        }

        // (7) THE TWO-SCALES STUDY (coordinator 12-07, FEATURE-PLAN 12 "TWO SCALES"; CPU only, the product scale unchanged): meso / synoptic
        // organisation at s_h 10.6 (the same stub map, mesoscale cells, regions, warp), the INDIVIDUAL clouds by an isotropic s_c. Faithful
        // approximation with the existing sheet: ScaleSheet(s_h 10.6, s_v = s_c, s_t, 1, width rule Vertical): every individual-cloud width
        // (the footprint band, band, rims, billow period, SingleCellWidthM) and every cloud height (layer base and top, H-geo: z_ref / s_c)
        // by s_c, cloud-material extinction x s_c (rule E-a: the optical depth kept). It approximates: (a) the layer BASE altitude is also / s_c
        // (the sheet has one vertical factor; the owner's split may keep bases at the atmosphere's s_v); (b) the weather map is the fixed stub
        // map (not re-scaled: s_h 10.6 already). s_c 10.6 "now" is the PRODUCT field (widths / 10.6 but heights / 3.0, W-h): an isotropic 10.6
        // would make the layer 3.5 x thinner than now. s_c 3.5 = the W-v field. Columns: product | s_c 3.5 | s_c 2.
        internal static DensityFieldSlice ScField(double sc)
        {
            ReDefinition.Atmospheres.BodyParameters.ScaleSheet wh = ReDefinition.Atmospheres.BodyParameters.ScaleSheet.ForHomeBody(600000.0,
                21549.425183089825, true, true, 101.324996948242, ReDefinition.Atmospheres.BodyParameters.VerticalScaleVariant.WidthHorizontalSv30);
            var sheet = new ReDefinition.Atmospheres.BodyParameters.ScaleSheet(wh.Sh, sc, wh.St, 1.0, ReDefinition.Atmospheres.BodyParameters.WidthRule.Vertical,
                wh.Reference);
            double[] k =
            {
                240.65000000000003, 246.36, 256.913, 262.157875, 267.99875000000003, 278, 294.76, 299.763, 305.41725, 309.65,
                305.41725, 299.763, 294.76, 278, 267.99875000000003, 262.157875, 256.913, 246.36, 240.65000000000003,
            };
            StubI1 stub = StubI1.Paint(sheet, new ReDefinition.Atmospheres.BodyParameters.SurfaceTemperatureProfile(k).ColumnAt(StubPlace.LatitudeDeg));
            return DensityFieldSlice.Build(stub);
        }

        // The near cumuli in a size x size window at (x0, y0): the Cu share at 1 m footprint on a size / 300 horizontal and depth / 80 vertical
        // grid; per connected body of the section at a quarter of the layer depth above the base (c > 0.5, at least 9 cells, not touching the
        // window edge): width = its area-equivalent diameter, height = the largest vertical extent (c > 0.5) of its columns; medians, the body
        // count, the bodies per km2 and the section's cover.
        internal static void BodyHeightWidth(DensityFieldSlice f, float x0, float y0, float size, out float medH, out float medW, out float medHW, out int n)
        {
            float perKm2, cover;
            BodyHeightWidth(f, x0, y0, size, out medH, out medW, out medHW, out n, out perKm2, out cover);
        }

        internal static void BodyHeightWidth(DensityFieldSlice f, float x0, float y0, float size, out float medH, out float medW, out float medHW, out int n,
            out float perKm2, out float cover)
        {
            float dx = size / 300f;
            FieldType t = f.Types[0];
            int nx = (int)(size / dx);
            float z0 = t.BaseM - DensityFieldSlice.LumpClamp * t.BaseLumpM, z1 = t.TopM;
            float dz = (z1 - z0) / 80f;
            int nz = (int)((z1 - z0) / dz) + 1;
            var ext = new float[nx * nx];
            var mid = new bool[nx * nx];
            float zMid = 0.5f * (t.BaseM + t.TopM) - 0.25f * (t.TopM - t.BaseM);
            for (int j = 0; j < nx; j++)
                for (int i = 0; i < nx; i++)
                {
                    float x = x0 + (i + 0.5f) * dx, y = y0 + (j + 0.5f) * dx, lo = float.MaxValue, hi = float.MinValue, clr;
                    for (int k = 0; k < nz; k++)
                    {
                        float z = z0 + (k + 0.5f) * dz;
                        if (f.Sample(x, y, z, 1f, 0f, 0f, 0f, 1f, 0f, out clr).CVol > 0.5f)
                        {
                            lo = Math.Min(lo, z);
                            hi = Math.Max(hi, z);
                        }
                    }
                    ext[j * nx + i] = hi > lo ? hi - lo + dz : 0f;
                    mid[j * nx + i] = f.Sample(x, y, zMid, 1f, 0f, 0f, 0f, 1f, 0f, out clr).CVol > 0.5f;
                }
            var seen = new bool[nx * nx];
            var hs = new List<float>();
            var ws = new List<float>();
            var hw = new List<float>();
            var stack = new Stack<int>();
            for (int s = 0; s < nx * nx; s++)
            {
                if (!mid[s] || seen[s]) continue;
                int area = 0;
                float h = 0f;
                bool edge = false;
                stack.Push(s);
                seen[s] = true;
                while (stack.Count > 0)
                {
                    int c = stack.Pop(), ci = c % nx, cj = c / nx;
                    area++;
                    h = Math.Max(h, ext[c]);
                    if (ci == 0 || cj == 0 || ci == nx - 1 || cj == nx - 1) edge = true;
                    foreach (int d in new[] { -1, 1, -nx, nx })
                    {
                        int q = c + d;
                        if (q < 0 || q >= nx * nx || seen[q] || !mid[q]) continue;
                        if ((d == -1 && ci == 0) || (d == 1 && ci == nx - 1)) continue;
                        seen[q] = true;
                        stack.Push(q);
                    }
                }
                if (area < 9 || edge) continue;
                float w = 2f * (float)Math.Sqrt(area * dx * dx / Math.PI);
                hs.Add(h);
                ws.Add(w);
                hw.Add(h / w);
            }
            n = hs.Count;
            medH = Median(hs);
            medW = Median(ws);
            medHW = Median(hw);
            int covered = 0;
            for (int s = 0; s < nx * nx; s++)
                if (mid[s]) covered++;
            cover = covered / (float)(nx * nx);
            perKm2 = n / (size * size * 1e-6f);
        }

        private static float Median(List<float> v)
        {
            if (v.Count == 0) return float.NaN;
            v.Sort();
            return v[v.Count / 2];
        }

        // One study line: the layers' base / top (body m), and per window (near cumuli of low_above about 1 km east of (3, 6) km; ground_up
        // overhead ahead of (0, -2) km; the window 1.2 km x 10.6 / s_cw, s_cw the width factor's inverse) bodies, median height, width, h / w,
        // bodies per km2, the section's cover.
        internal static string StudyLine(string name, DensityFieldSlice f)
        {
            FieldType cu = f.Types[0], sc = f.Types[1];
            // the width factor relative to the product's 1 / 10.6 (FootprintField: PeriodM = PeriodRefM x the sheet's width factor)
            float swInv = (float)(10.6 * f.Foot.PeriodM / FootprintField.PeriodRefM);
            var sb = new System.Text.StringBuilder(string.Format(CultureInfo.InvariantCulture,
                "{0}: Cu base {1:0} top {2:0} m (depth {3:0} m), Sc base {4:0} top {5:0} m;", name, cu.BaseM, cu.TopM, cu.TopM - cu.BaseM, sc.BaseM, sc.TopM));
            float size = Math.Min(8000f, 1200f * swInv);
            foreach (var wdw in new[] { new { V = "low_above", X = 3400f, Y = 5400f }, new { V = "ground_up", X = 0f, Y = -1600f } })
            {
                float h, w, hw, pk, cov;
                int n;
                BodyHeightWidth(f, wdw.X, wdw.Y - 0.5f * (size - 1200f), size, out h, out w, out hw, out n, out pk, out cov);
                sb.Append(string.Format(CultureInfo.InvariantCulture,
                    " {0} (window {1:0} m): {2} bodies, median height {3:0} m, width {4:0} m, h / w {5:0.00}, {6:0.0} bodies / km2, section cover {7:0.00};",
                    wdw.V, size, n, h, w, hw, pk, cov));
            }
            return sb.ToString();
        }

        [TestMethod, TestCategory("Explore")]
        public void ExploreScaleVariants()
        {
            var cols = new[]
            {
                new { T = "now", N = "s_c 10.6 now (product: widths / 10.6, heights / 3.0)", F = DensityFieldSliceTests.Field },
                new { T = "sc35", N = "s_c 3.5 isotropic (= W-v)", F = WvField },
                new { T = "sc2", N = "s_c 2 isotropic", F = ScField(2.0) },
            };
            var lines = new List<string>();
            foreach (var c in cols)
            {
                lines.Add(StudyLine(c.N, c.F));
                Console.WriteLine(lines[lines.Count - 1]);
                File.WriteAllLines(Path.Combine(Out, "f7_study.txt"), lines);
            }
            foreach (var c in cols)
                foreach (string v in new[] { "ground_up", "low_above", "flight_3km", "orbit_nadir" })
                    Render("f7_" + c.T + "_" + v, c.F, v, 480, 270, 960, 540, 1);
        }

        // (4) horizon tabs, deck dashes, bottom rows: the ground_up horizon crop (600, 880) 480 x 200 and the ground_up_deck crop (600, 780)
        // 480 x 300 with the laws in FS12_ROWLAWS (default the FS11 one-point tap, the tap off and the fine reference), the per-pixel terms.
        [TestMethod, TestCategory("Explore")]
        public void ExploreHorizonRows()
        {
            DensityFieldSlice p = DensityFieldSliceTests.Field;
            string only = Environment.GetEnvironmentVariable("FS12_ROWLAWS");
            TapLaw[] laws = string.IsNullOrEmpty(only)
                ? new[] { TapLaw.OnePointFs11, TapLaw.Off, TapLaw.Fine }
                : Array.ConvertAll(only.Split(','), s => (TapLaw)Enum.Parse(typeof(TapLaw), s));
            foreach (TapLaw law in laws)
                WithLaw(law, () =>
                {
                    Render("f4_gu_" + law, p, "ground_up", 600, 880, 480, 200, 1);
                    Render("f4_deck_" + law, p, "ground_up_deck", 600, 780, 480, 300, 1);
                });
        }

        // (8) the sheet crops (480 x 300 of the scene's frame, single frame): the FS11 state (the one-point tap of FS11, the light about the
        // camera, the FS11 near_side pose) and the FS12 product, beside the GPU FS8 / FS10 / FS11 crops at the same coordinates.
        internal static readonly int[][] SheetCrops =
        {
            new[] { 720, 150 }, new[] { 600, 780 }, new[] { 360, 780 }, new[] { 600, 780 }, new[] { 720, 390 }, new[] { 720, 400 }, new[] { 720, 390 },
            new[] { 720, 390 },
        };

        internal static readonly string[] SheetViews =
            { "low_above", "ground_up", "ground_up_high", "ground_up_deck", "near_side", "flight_3km", "orbit_nadir", "orbit_slant" };

        [TestMethod, TestCategory("Explore")]
        public void ExploreSheetCrops()
        {
            DensityFieldSlice p = DensityFieldSliceTests.Field;
            string state = Environment.GetEnvironmentVariable("FS12_SHEET_STATE") ?? "both";
            for (int i = 0; i < SheetViews.Length; i++)
            {
                string v = SheetViews[i];
                int x0 = SheetCrops[i][0], y0 = SheetCrops[i][1];
                if (state != "fs12")
                {
                    UseLayCentre = false;
                    try
                    {
                        if (v == "near_side")
                        {
                            // the FS11 pose, rendered through a local camera (the product pose moved)
                            WithLaw(TapLaw.OnePointFs11, () => RenderCamera("f8_fs11_" + v, p, LocalCamera(1900.0, 6000.0, 250.0, 90.0, 0.0), x0, y0, 480, 300));
                        }
                        else WithLaw(TapLaw.OnePointFs11, () => Render("f8_fs11_" + v, p, v, x0, y0, 480, 300, 1));
                    }
                    finally
                    {
                        UseLayCentre = true;
                    }
                }
                if (state != "fs11") Render("f8_fs12_" + v, p, v, x0, y0, 480, 300, 1);
            }
        }

        // Render with a given camera (the scene's resolution) instead of a named pose: the pose override for the FS11 near_side column.
        internal static double RenderCamera(string tag, DensityFieldSlice f, MarchCamera cam, int x0, int y0, int w, int h)
        {
            cameraOverride = cam;
            try
            {
                return Render(tag, f, "near_side", x0, y0, w, h, 1);
            }
            finally
            {
                cameraOverride = null;
            }
        }

        private static MarchCamera cameraOverride;

        // FS12 review (2): the light volume's lay (camera-centred, FS11; LayCentre, FS12 first) times the window fade (4 voxels, the product;
        // FS12_FADES) at flight_3km, deck_edge_above, flight_20km (the frame centre 480 x 300), orbit_slant (the cu_high patch) and limb, with
        // the tap law of FS12_FADELAW (default the product's).
        [TestMethod, TestCategory("Explore")]
        public void ExploreWindowFade()
        {
            DensityFieldSlice p = DensityFieldSliceTests.Field;
            string lawName = Environment.GetEnvironmentVariable("FS12_FADELAW");
            TapLaw law = string.IsNullOrEmpty(lawName) ? TapLaw.Built : (TapLaw)Enum.Parse(typeof(TapLaw), lawName);
            string fades = Environment.GetEnvironmentVariable("FS12_FADES") ?? "4,16,32";
            var crops = new[]
            {
                new { V = "flight_3km", X = 720, Y = 390, W = 480, H = 300 }, new { V = "deck_edge_above", X = 720, Y = 390, W = 480, H = 300 },
                new { V = "flight_20km", X = 720, Y = 390, W = 480, H = 300 }, new { V = "orbit_slant", X = 880, Y = 430, W = 260, H = 150 },
                new { V = "limb", X = 700, Y = 470, W = 560, H = 160 }, new { V = "low_above", X = 720, Y = 150, W = 480, H = 300 },
            };
            string offs = Environment.GetEnvironmentVariable("FS12_FOOTOFFS") ?? "";
            string lays = Environment.GetEnvironmentVariable("FS12_LAYS") ?? "cam,lay";
            float off0 = FieldLightVolume.FootLevelOffset;
            try
            {
                WithLaw(law, () =>
                {
                    foreach (string os in (offs.Length > 0 ? offs : off0.ToString(CultureInfo.InvariantCulture)).Split(','))
                    {
                        FieldLightVolume.FootLevelOffset = float.Parse(os, CultureInfo.InvariantCulture);
                        foreach (string fs in fades.Split(','))
                        {
                            float fade = float.Parse(fs, CultureInfo.InvariantCulture);
                            FieldLightVolume.FadeOverride = fade;
                            foreach (string ls in lays.Split(','))
                            {
                                UseLayCentre = ls == "lay";
                                foreach (var c in crops)
                                    Render("f9_" + c.V + "_" + ls + "_f" + fs + (offs.Length > 0 ? "_o" + os : "") + "_" + law, p, c.V, c.X, c.Y, c.W, c.H, 1);
                            }
                        }
                    }
                });
            }
            finally
            {
                FieldLightVolume.FadeOverride = float.NaN;
                FieldLightVolume.FootLevelOffset = off0;
                UseLayCentre = true;
            }
        }

        // (1) the candidate laws at the same crop.
        [TestMethod, TestCategory("Explore")]
        public void ExploreFanStreakCandidates()
        {
            DensityFieldSlice p = DensityFieldSliceTests.Field;
            string only = Environment.GetEnvironmentVariable("FS12_LAWS");
            TapLaw[] laws = string.IsNullOrEmpty(only)
                ? new[] { TapLaw.TwoPoint, TapLaw.Proj, TapLaw.ProjNoSlab }
                : Array.ConvertAll(only.Split(','), s => (TapLaw)Enum.Parse(typeof(TapLaw), s));
            foreach (TapLaw law in laws)
                WithLaw(law, () =>
                {
                    // Built after FS12 (1) is the product's new law: its own tag (f1_high_Built is the FS11 state, rendered before the change)
                    Render("f1_high_" + (law == TapLaw.Built ? "fs12" : law.ToString()), p, "ground_up_high", 360, 780, 480, 300, 1);
                });
        }
    }
}
