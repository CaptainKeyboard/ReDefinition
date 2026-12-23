using System;
using System.Collections.Generic;
using System.Globalization;
using ReDefinition.Atmospheres.CameraPose;
using ReDefinition.Atmospheres.DensityField.Host;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

namespace ReDefinition.Atmospheres
{
    // S0 P09 THE NEW CAPTURE LOADER AND REPLAY (S0-PLAN P09: "new loader (only PinReplayScene's depth/camera loading taken over)"; P9-v4 2.2:
    // "(2) the same camera path replayed for H frames"). From a capture folder (S0Capture) it binds a fresh FieldHostRenderer over the same
    // product field (rebuilt from the capture's inputs, or the game host's own build; the definition hash must be the capture's), puts the
    // frame core where the game's stood (FieldHostFrame.Resume with the pose before the first frame), restores the renderer's state and the
    // bound resources at its first frame (FieldHostRenderer.RestoreAtNextFrame: history colour / d_c, both light volumes, the lay schedule),
    // binds the captured scene colour (blitted into the camera target at the composite point) and depth (the game frame's _Depth00, bound
    // as _Depth00), and steps
    // the H captured poses one render frame each. Every replayed frame's core values and uploaded constants are compared with the
    // capture's bit for bit (the I11-S "raw constant buffers as uploaded" check; _PrevDelta.w, the motion-vector pass's wall-clock dt, is
    // left out and named). After the H frames the replay holds the last pose (the game's UT stepping on by the captured mean dt): the
    // timing hold of T1b.
    // Taken over from PinReplayScene: the scene depth loading (the float32 .npy, S0Capture.ReadNpy) and the camera's set-up from the
    // capture (the projection matrix and the pixel size). Everything else is new.
    internal sealed class S0CaptureReplay : IDisposable
    {
        internal readonly S0Capture Capture;
        internal readonly string Folder;
        private readonly FieldBuild build;
        private FieldHostRenderer renderer;
        private FieldHostFrame core;
        private readonly List<UnityEngine.Object> owned = new List<UnityEngine.Object>();
        private int step;
        private double meanDt;

        internal int ConstantsMismatchFrames { get; private set; }
        internal int CoreMismatchFrames { get; private set; }
        internal string FirstMismatch { get; private set; }
        internal int ConstantsCompared { get; private set; }
        internal FieldHostRenderer Renderer { get { return renderer; } }
        internal bool ReplayDone { get { return step >= Capture.Frames.Count; } }
        internal int Step { get { return step; } }

        // The names left out of the constants' comparison: the wall-clock dt of the motion-vector pass (pass 3 is not recorded in S0).
        internal static readonly string[] NotCompared = { "comp._PrevDelta" };

        // the quality tier the replay's frame core runs at (numeric QualityTier; FieldHostFrame.NMaxForTier: the capture's constants carry the N_max)
        private readonly int tier;

        private S0CaptureReplay(S0Capture capture, string folder, FieldBuild build, int tier)
        {
            Capture = capture;
            Folder = folder;
            this.build = build;
            this.tier = tier;
        }

        // The capture and its field: the given build (the game host's, kept on the CPU while the host is off) or one rebuilt from the
        // capture's inputs with the tables from tablesDir. Null with the reason when the definition hash is not the capture's. tier: the
        // quality tier the capture was taken at (the game host's tier in force).
        internal static S0CaptureReplay Load(string folder, FieldBuild given, string tablesDir, int tier, out string error)
        {
            S0Capture c = S0Capture.Load(folder);
            FieldBuild b = given ?? c.Inputs.Build(tablesDir);
            if (b.DefinitionHash != c.DefinitionHash)
            {
                error = "the field's definition hash " + b.DefinitionHash.ToString("x16") + " is not the capture's " + c.DefinitionHash.ToString("x16");
                return null;
            }
            if (c.Frames.Count == 0)
            {
                error = "the capture has no frame";
                return null;
            }
            error = null;
            return new S0CaptureReplay(c, folder, b, tier);
        }

        internal FieldBuild Build { get { return build; } }

        // The capture's projection as a matrix (column-major as Unity's indexer m[row, col] = values[row + 4 col]).
        internal Matrix4x4 Projection()
        {
            var m = new Matrix4x4();
            for (int i = 0; i < 16; i++) m[i] = Capture.Projection[i];
            return m;
        }

        // Binds the renderer and stages the restore; the next Step draws the capture's first frame. False with the reason.
        internal bool Begin(out string error)
        {
            // GF-BLOCKS (D-GF-51, blocks2 check F3): a capture made before the stored column frames has no frame blobs; its replay would read
            // the new frame volumes uninitialised until each coarse cascade's slice 0 refilled (16 - 64 frames), and its coarse lays differ
            // anyway: refused, like a capture without its volume blobs
            if (Capture.Blob(S0Capture.Frame0) == null || Capture.Blob(S0Capture.Frame1) == null)
            {
                error = "the capture has no light-volume frame blobs (" + S0Capture.Frame0 + " / " + S0Capture.Frame1
                        + "): it predates D-GF-51; capture again";
                return false;
            }
            renderer = FieldHostRenderer.Create(out error);
            if (renderer == null) return false;
            renderer.Bind(build.Field, build.Place(), build.Noise, build.Ceiling);
            renderer.RecordUploads = true;
            core = build.Core(tier);
            core.Resume(Capture.FirstIndex, Capture.Previous);
            try
            {
                renderer.SceneOverride = Image(S0Capture.SceneColour, TextureFormat.RGBAFloat, 4);
                renderer.DepthOverride = Image(S0Capture.SceneDepth, TextureFormat.RFloat, 1);
                renderer.RestoreAtNextFrame(new FieldHostRenderer.Restore
                {
                    State = Capture.State,
                    HistoryColour = Raw2D(S0Capture.HistoryColour),
                    HistoryDistance = Raw2D(S0Capture.HistoryDistance),
                    Volume0 = Raw3D(S0Capture.Volume0),
                    Volume1 = Raw3D(S0Capture.Volume1),
                    Frame0 = Raw3D(S0Capture.Frame0),
                    Frame1 = Raw3D(S0Capture.Frame1),
                });
            }
            catch (Exception e)
            {
                error = "the capture's textures: " + e.GetType().Name + ": " + e.Message;
                return false;
            }
            double sum = 0.0;
            int n = 0;
            foreach (S0CaptureFrame f in Capture.Frames)
                if (f.HistoryValid)
                {
                    sum += f.DtUt;
                    n++;
                }
            meanDt = n > 0 ? sum / n : 1.0 / 60.0;
            step = 0;
            error = null;
            return true;
        }

        // One render frame: the next captured pose (or the hold), the frame core, the game's UT to the field's phases, the frame's passes.
        internal string[] StepFrame(Camera cam)
        {
            int n = Capture.Frames.Count;
            HostPose p;
            if (step < n) p = Capture.Frames[step].Pose;
            else
            {
                p = Capture.Frames[n - 1].Pose;
                p.RenderUt += (step - n + 1) * meanDt;
            }
            HostFrame f = core.Step(p);
            renderer.SetTime(p.RenderUt);
            renderer.SceneDepthMaxM = CapturedDepthMaxM(Capture.Frames[Math.Min(step, n - 1)]);
            string[] passes = renderer.Frame(cam, f, true, true);
            if (step < n) Check(Capture.Frames[step], f, passes);
            step++;
            return passes;
        }

        private void Check(S0CaptureFrame want, HostFrame got, string[] passes)
        {
            if (got.Index != want.Index || got.HistoryValid != want.HistoryValid || !got.DtUt.Equals(want.DtUt) || !FieldHostPlan.TouchesScreen(passes))
            {
                CoreMismatchFrames++;
                if (FirstMismatch == null)
                    FirstMismatch = "frame " + step + ": core index " + got.Index + "/" + want.Index + ", history " + got.HistoryValid + "/" + want.HistoryValid + ", dt "
                                    + got.DtUt.ToString("G17", CultureInfo.InvariantCulture) + "/" + want.DtUt.ToString("G17", CultureInfo.InvariantCulture)
                                    + ", drawn " + FieldHostPlan.TouchesScreen(passes);
            }
            string diff = CompareConstants(want.Constants, renderer.Uploaded());
            ConstantsCompared++;
            if (diff != null)
            {
                ConstantsMismatchFrames++;
                if (FirstMismatch == null) FirstMismatch = "frame " + step + ": " + diff;
            }
        }

        // The game frame's greatest counting scene depth (_Depth00Range.w, the host's AerialPerspectivePlan.SceneDepthMaxM); 0 in a capture
        // made before it existed. Engine-free.
        internal static float CapturedDepthMaxM(S0CaptureFrame f)
        {
            float[] v;
            return f.Constants.TryGetValue("comp._Depth00Range", out v) && v.Length == 4 ? v[3] : 0f;
        }

        // null when every captured constant (NotCompared aside) was uploaded again with the same bits and nothing else was; else the first
        // difference. Engine-free.
        internal static string CompareConstants(SortedDictionary<string, float[]> want, SortedDictionary<string, float[]> got)
        {
            foreach (KeyValuePair<string, float[]> kv in want)
            {
                float[] g;
                if (!got.TryGetValue(kv.Key, out g)) return kv.Key + " not uploaded";
                if (g.Length != kv.Value.Length) return kv.Key + " has " + g.Length + " values, not " + kv.Value.Length;
                int last = Array.IndexOf(NotCompared, kv.Key) >= 0 ? kv.Value.Length - 1 : kv.Value.Length;
                for (int i = 0; i < last; i++)
                {
                    if (BitConverter.ToInt32(BitConverter.GetBytes(g[i]), 0) != BitConverter.ToInt32(BitConverter.GetBytes(kv.Value[i]), 0))
                        return kv.Key + "[" + i + "] " + g[i].ToString("G9", CultureInfo.InvariantCulture) + " != " + kv.Value[i].ToString("G9", CultureInfo.InvariantCulture);
                }
            }
            foreach (string k in got.Keys)
                if (!want.ContainsKey(k)) return k + " uploaded but not in the capture";
            return null;
        }

        // --- the capture's textures ----------------------------------------------------------------------------------------------------

        private Texture2D Image(string name, TextureFormat f, int channels)
        {
            int c;
            float[] v = Capture.ReadImage(Folder, name, out c);
            if (c != channels) throw new InvalidOperationException(name + " has " + c + " channels, not " + channels);
            var t = new Texture2D(Capture.Width, Capture.Height, f, false, true) { name = "S0 replay " + name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
            t.SetPixelData(v, 0);
            t.Apply(false, true);
            owned.Add(t);
            return t;
        }

        private Texture2D Raw2D(string name)
        {
            S0CaptureBlob b = Capture.Blob(name);
            byte[] bytes = Capture.ReadRaw(Folder, name);
            GraphicsFormat g = Format(b);
            var t = new Texture2D(b.Width, b.Height, g, TextureCreationFlags.None) { name = "S0 replay " + name, filterMode = FilterMode.Point };
            t.SetPixelData(bytes, 0);
            t.Apply(false, true);
            owned.Add(t);
            return t;
        }

        private Texture3D Raw3D(string name)
        {
            S0CaptureBlob b = Capture.Blob(name);
            byte[] bytes = Capture.ReadRaw(Folder, name);
            GraphicsFormat g = Format(b);
            var t = new Texture3D(b.Width, b.Height, b.Depth, g, TextureCreationFlags.None) { name = "S0 replay " + name, filterMode = FilterMode.Point };
            t.SetPixelData(bytes, 0);
            t.Apply(false, true);
            owned.Add(t);
            return t;
        }

        private static GraphicsFormat Format(S0CaptureBlob b)
        {
            if (b == null) throw new InvalidOperationException("a blob is missing");
            return (GraphicsFormat)Enum.Parse(typeof(GraphicsFormat), b.Format);
        }

        public void Dispose()
        {
            if (renderer != null) renderer.Dispose();
            renderer = null;
            foreach (UnityEngine.Object o in owned)
                if (o != null) UnityEngine.Object.Destroy(o);
            owned.Clear();
        }
    }
}
