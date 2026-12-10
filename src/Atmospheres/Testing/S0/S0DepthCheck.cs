using System;
using ReDefinition.Atmospheres.DensityField.Host;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres
{
    // THE HOST'S DEPTH SELF-CHECK (K1 fix of P07 N6, 12-10). K1 showed the live host without Camera 00's depth: the SetGlobalTexture of
    // BuiltinRenderTextureType.Depth was "not found" every frame and the merged distance read a 16 x 16 texture (a cloud-free block of
    // 0.64 m in one corner, the body sphere everywhere else). The host now reads the global _CameraDepthTexture as the layer pass does in
    // game. This check proves it in every K start: one drawn frame's raw depth as pass 0 read it (composite pass 4 at DepthBound) and its
    // merged distance are read back, and
    //   share         the share of pixels with a scene depth (raw > 0)
    //   centre_min_m  the nearest merged distance in the centre window: at V5 the held pod stands 300 m below the camera in the centre,
    //                 so a real depth gives a few hundred metres; without the depth the rays end at the body sphere (~100 km)
    //   corner        K1's symptom: the corner block constant and non-zero with no depth anywhere else
    //   ground_ok     while the body's ground is drawn (PQS active), at least half the picture holds a depth
    // The analysis is engine-free (tests); S0DepthTap records the two copies in a drawn frame.
    // K1-FIXES-CHECK N1 (12-10): a constant or colour-as-depth source passes share / corner / a centre upper bound, so two checks it
    // cannot pass: centre_min_m has a LOWER bound too (the pod at 300 m, not a colour read as 0.2-6 m), and the far median: the merged
    // distance's median outside the centre window must lie at the ground (V5: the camera 100 km above the place, the ground 93-100 km
    // below it at nadir, up to ~180 km at the corners; a colour read as depth gives metres). distinct_values (raw > 0, by bits) is the
    // record that a real depth varies (the K1 colour had 3 263 distinct half-float values, so it is a record and a bar only together with
    // the ground being drawn). N2: the global depth texture's size at the frame's event (pass 5) against the internal target's size.
    internal sealed class S0DepthResult
    {
        internal double Share;
        internal double CentreMinM;
        internal bool CornerArtifact;
        internal double CornerMergedM;
        internal int DistinctValues;
        internal double FarMedianM;
    }

    internal static class S0DepthCheck
    {
        internal const int CornerPx = 16;
        internal const int CentreHalfPx = 16;
        // the pod at V5 stands 300 m below the camera (S0Views V5StubNadir); anything nearer than 1 km is not the ground or the sphere
        internal const double CentreMaxM = 1000.0;
        // the pod's top is ~297 m from the camera; a colour read as depth gives 0.2-6 m
        internal const double CentreMinM = 100.0;
        internal const double GroundShareMin = 0.5;
        // V5: the ground below the camera at 100 km (Kerbin's terrain at most ~6.8 km): the far median at least 90 km
        internal const double FarMedianMinM = 90000.0;
        internal const int DistinctMin = 1000;

        // raw: the raw depth (reversed Z, 0 = nothing); merged: pass 0's distance (m); both w x h, rows bottom first.
        internal static S0DepthResult Analyse(float[] raw, float[] merged, int w, int h)
        {
            if (raw == null || merged == null || raw.Length != w * h || merged.Length != w * h) throw new ArgumentException("the depth images are not w x h");
            var r = new S0DepthResult();
            int withDepth = 0;
            for (int i = 0; i < raw.Length; i++)
                if (raw[i] > 0f) withDepth++;
            r.Share = withDepth / (double)raw.Length;
            double min = double.PositiveInfinity;
            int cx = w / 2, cy = h / 2;
            for (int y = Math.Max(0, cy - CentreHalfPx); y <= Math.Min(h - 1, cy + CentreHalfPx); y++)
            for (int x = Math.Max(0, cx - CentreHalfPx); x <= Math.Min(w - 1, cx + CentreHalfPx); x++)
                min = Math.Min(min, merged[y * w + x]);
            r.CentreMinM = min;
            r.CornerMergedM = merged[0];
            r.CornerArtifact = CornerArtifact(raw, w, h, withDepth);
            var distinct = new System.Collections.Generic.HashSet<int>();
            var far = new System.Collections.Generic.List<float>(merged.Length);
            for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = y * w + x;
                if (raw[i] > 0f) distinct.Add(BitConverter.ToInt32(BitConverter.GetBytes(raw[i]), 0));
                if (Math.Abs(x - cx) > CentreHalfPx || Math.Abs(y - cy) > CentreHalfPx) far.Add(merged[i]);
            }
            r.DistinctValues = distinct.Count;
            far.Sort();
            r.FarMedianM = far.Count > 0 ? far[far.Count / 2] : double.NaN;
            return r;
        }

        // The ground's depth varies: at least DistinctMin raw values while the ground is drawn (a record without it).
        internal static bool DistinctOk(bool groundActive, int distinct)
        {
            return !groundActive || distinct >= DistinctMin;
        }

        // Pass 5's size equals the internal target's (pass 0 loads the depth at the target's pixel).
        internal static bool SizeEqual(float texW, float texH, int w, int h)
        {
            return texW == w && texH == h;
        }

        // K1's symptom: every raw value of the corner block bit-identical and non-zero, and no depth outside it.
        internal static bool CornerArtifact(float[] raw, int w, int h, int withDepth)
        {
            int n = Math.Min(CornerPx, Math.Min(w, h));
            float v = raw[0];
            if (!(v > 0f)) return false;
            int inBlock = 0;
            for (int y = 0; y < n; y++)
            for (int x = 0; x < n; x++)
            {
                float c = raw[y * w + x];
                if (BitConverter.ToInt32(BitConverter.GetBytes(c), 0) != BitConverter.ToInt32(BitConverter.GetBytes(v), 0)) return false;
                inBlock++;
            }
            return withDepth == inBlock;
        }

        internal static bool GroundOk(bool groundActive, double share)
        {
            return !groundActive || share >= GroundShareMin;
        }
    }

    // The copies in one drawn frame: at DepthBound the raw depth (pass 4), at After the merged distance. Set as
    // FieldHostRenderer.CompositePoint by S0Probe while it checks; nothing else uses the composite point then.
    internal sealed class S0DepthTap : IDisposable
    {
        private RenderTexture raw, merged, size;
        private bool copiedRaw;

        // pass 5's reading of the global depth texture's size (NaN where not read)
        internal float TextureWidth = float.NaN, TextureHeight = float.NaN;

        internal bool Done { get; private set; }
        internal string Failure { get; private set; }
        internal int Width { get; private set; }
        internal int Height { get; private set; }

        internal void OnCompositePoint(FieldHostRenderer.CompositeStage stage, CommandBuffer cmd, FieldHostRenderer r)
        {
            if (Done) return;
            if (stage == FieldHostRenderer.CompositeStage.DepthBound)
            {
                if (!r.CanCopyDepth)
                {
                    Failure = "the composite has no depth-copy pass " + FieldHostRenderer.PassDepthCopy;
                    Done = true;
                    return;
                }
                RenderTexture m = r.MergedDistance;
                if (m == null) return;
                Width = m.width;
                Height = m.height;
                raw = New("S0 depth check raw");
                merged = New("S0 depth check merged");
                r.RecordDepthCopy(cmd, raw);
                if (r.CanReadDepthSize)
                {
                    size = new RenderTexture(1, 1, 0, RenderTextureFormat.RGFloat, RenderTextureReadWrite.Linear) { name = "S0 depth check size", filterMode = FilterMode.Point };
                    size.Create();
                    r.RecordDepthSize(cmd, size);
                }
                copiedRaw = true;
            }
            else if (stage == FieldHostRenderer.CompositeStage.After && copiedRaw)
            {
                cmd.CopyTexture(r.MergedDistance, merged);
                Done = true;
            }
        }

        private RenderTexture New(string name)
        {
            var rt = new RenderTexture(Width, Height, 0, RenderTextureFormat.RFloat, RenderTextureReadWrite.Linear) { name = name, filterMode = FilterMode.Point };
            rt.Create();
            return rt;
        }

        // The two images (blocking readback; outside any timing window). Null with Failure set.
        internal S0DepthResult Read()
        {
            if (!Done || raw == null || merged == null)
            {
                if (Failure == null) Failure = "no drawn frame was copied";
                return null;
            }
            try
            {
                if (size != null)
                {
                    AsyncGPUReadbackRequest req = AsyncGPUReadback.Request(size, 0);
                    req.WaitForCompletion();
                    if (!req.hasError)
                    {
                        Unity.Collections.NativeArray<float> s = req.GetData<float>();
                        TextureWidth = s[0];
                        TextureHeight = s[1];
                    }
                }
                return S0DepthCheck.Analyse(S0CaptureWriter.Floats(raw, TextureFormat.RFloat), S0CaptureWriter.Floats(merged, TextureFormat.RFloat), Width, Height);
            }
            catch (Exception e)
            {
                Failure = e.GetType().Name + ": " + e.Message;
                return null;
            }
        }

        public void Dispose()
        {
            foreach (RenderTexture rt in new[] { raw, merged, size })
                if (rt != null)
                {
                    rt.Release();
                    UnityEngine.Object.Destroy(rt);
                }
            raw = null;
            merged = null;
            size = null;
        }
    }
}
