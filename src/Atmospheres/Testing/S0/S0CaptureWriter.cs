using System;
using System.Collections.Generic;
using System.IO;
using ReDefinition.Atmospheres.CameraPose;
using ReDefinition.Atmospheres.DensityField.Host;
using Unity.Collections;
using UnityEngine;
using UnityEngine.Rendering;

namespace ReDefinition.Atmospheres
{
    // S0 P09 THE CAPTURE AT THE COMPOSITE POINT (written by S0Probe in the game, by the player's p09-capture scene from the same code).
    // Wiring: OnPose on every frame core step (S0FieldHost.PoseTap in the game), OnCompositePoint on FieldHostRenderer.CompositePoint.
    // Arm() makes the next DRAWING frame M the first: at its Before stage the renderer's state (FieldHostRenderer.Snapshot: ping-pong, live
    // history, the lay schedule) is taken and the history colour / d_c and both light volumes are copied in the frame's own buffer, so they
    // are the contents the frame reads; then H = 64 consecutive drawing frames give their pose, frame core values and uploaded constants;
    // at the Before stage of the last frame the camera's colour (the scene at the census event, before our passes) and at its DepthBound
    // stage the depth the merged distance reads (_Depth00 as bound, composite pass 4) are copied, at its After stage the accumulation,
    // d_c, the merged distance and the composited colour. Write() then reads everything back (blocking; outside any timing window) and
    // writes the folder (S0Capture). A frame that is not drawn, a gap in the render frames or a
    // pose without its frame stops the capture (Failed with the reason).
    // T1b FIX AFTER K1 (12-10): (1) the first frame M is taken only when the pose of frame M - 1 was seen (or M has no history): in the
    // game the tap is set in the same frame as Arm(), so the first drawing frame was the first pose the writer saw and the record had no
    // pose before a frame with history (K1 V5.t1b: frame 0 replayed without history, core and constants mismatched). (2) The scene depth
    // (first and last frame) is copied at CompositeStage.DepthBound through the frame's own _Depth00 binding (composite pass 4), not by
    // a Blit of BuiltinRenderTextureType.Depth: in K1 that Blit logged "built-in render texture type 3 not found ... (Blit source)" and
    // wrote the camera's colour (scene_depth.npy equal to scene_colour.npy's red channel in every pixel).
    internal sealed class S0CaptureWriter : IDisposable
    {
        private enum Phase { Idle, Armed, Recording, Recorded, Failed }

        private Phase phase = Phase.Idle;
        private HostPose? lastPose, poseBefore;
        // the frame core indices of lastPose and poseBefore (-1: none)
        private long lastIndex = -1, beforeIndex = -1;
        private HostPose pose;
        private HostFrame frame;
        private bool posePending;
        private long firstIndex;
        private HostPose? previous;
        private FieldHostRenderer.State state;
        private readonly List<S0CaptureFrame> frames = new List<S0CaptureFrame>();
        private readonly List<RenderTexture> owned = new List<RenderTexture>();
        private RenderTexture histColour, histDist, vol0, vol1, frame0, frame1, sceneColour, sceneDepth, firstDepth, outColour, outCloud, outDist, outMerged;
        private int width, height;

        internal string Failure { get; private set; }
        internal bool Recorded { get { return phase == Phase.Recorded; } }
        internal bool Done { get { return phase == Phase.Recorded || phase == Phase.Failed; } }
        internal int FramesRecorded { get { return frames.Count; } }

        internal void Arm()
        {
            Release();
            frames.Clear();
            Failure = null;
            phase = Phase.Armed;
        }

        internal void OnPose(HostPose p, HostFrame f)
        {
            if (phase == Phase.Recording && posePending) Stop("a pose came without its drawn frame (frame core index " + frame.Index + ")");
            poseBefore = lastPose;
            beforeIndex = lastIndex;
            lastPose = p;
            lastIndex = f.Index;
            pose = p;
            frame = f;
            posePending = true;
        }

        // Whether a frame may be the capture's first: without history it needs nothing before it; with history the pose of the frame
        // core's previous step (index - 1) must be known, so the replay's FieldHostFrame.Resume steps it again. Engine-free.
        internal static bool CanStartAt(bool historyValid, long index, bool poseBeforeKnown, long poseBeforeIndex)
        {
            return !historyValid || (poseBeforeKnown && poseBeforeIndex == index - 1);
        }

        // The current pose's frame could start the capture (the rule above for the last OnPose).
        internal bool CurrentFrameCanStart
        {
            get { return frame != null && CanStartAt(frame.HistoryValid, frame.Index, poseBefore.HasValue, beforeIndex); }
        }

        // The pose a capture starting at the current frame records as the one before it (null without history).
        internal HostPose? CurrentPrevious
        {
            get { return frame != null && frame.HistoryValid ? poseBefore : null; }
        }

        // A record is consistent when its first frame with history carries the pose before it. Engine-free.
        internal static bool ConsistentStart(bool firstHistoryValid, bool previousKnown)
        {
            return !firstHistoryValid || previousKnown;
        }

        internal void OnCompositePoint(FieldHostRenderer.CompositeStage stage, CommandBuffer cmd, FieldHostRenderer r)
        {
            if (phase != Phase.Armed && phase != Phase.Recording) return;
            if (!posePending || frame == null)
            {
                if (phase == Phase.Recording) Stop("a drawn frame came without its pose");
                return;
            }
            if (stage == FieldHostRenderer.CompositeStage.Before) Before(cmd, r);
            else if (stage == FieldHostRenderer.CompositeStage.DepthBound) DepthBound(cmd, r);
            else After(cmd, r);
        }

        private void Before(CommandBuffer cmd, FieldHostRenderer r)
        {
            if (phase == Phase.Armed)
            {
                FieldHostRenderer.State s = r.Snapshot();
                // the first frame must draw from a laid volume (a first lay draws nothing; the capture starts later)
                if (!s.Lay.HasDraw || r.HistoryColour == null) return;
                // the pose before a frame with history must be known (the tap may have been set in this very frame): start later
                if (!CurrentFrameCanStart) return;
                if (!r.CanCopyDepth)
                {
                    Stop("the composite has no depth-copy pass " + FieldHostRenderer.PassDepthCopy + " (a bundle built before the T1b fix)");
                    return;
                }
                state = s;
                firstIndex = frame.Index;
                previous = CurrentPrevious;
                width = r.HistoryColour.width;
                height = r.HistoryColour.height;
                histColour = Like(r.HistoryColour, "S0 capture history colour");
                histDist = Like(r.HistoryDistance, "S0 capture history d_c");
                vol0 = Like(r.Volume(0), "S0 capture light volume 0");
                vol1 = Like(r.Volume(1), "S0 capture light volume 1");
                cmd.CopyTexture(r.HistoryColour, histColour);
                cmd.CopyTexture(r.HistoryDistance, histDist);
                cmd.CopyTexture(r.Volume(0), vol0);
                cmd.CopyTexture(r.Volume(1), vol1);
                // GF-BLOCKS (D-GF-51): the volumes' column frames
                frame0 = Like(r.FrameVolume(0), "S0 capture light frame 0");
                frame1 = Like(r.FrameVolume(1), "S0 capture light frame 1");
                cmd.CopyTexture(r.FrameVolume(0), frame0);
                cmd.CopyTexture(r.FrameVolume(1), frame1);
                firstDepth = New(RenderTextureFormat.RFloat, "S0 capture first depth");
                phase = Phase.Recording;
            }
            if (phase == Phase.Recording && frames.Count == S0Capture.H - 1)
            {
                // the last frame: the scene colour at the census event, before our passes (its depth at DepthBound)
                sceneColour = New(RenderTextureFormat.ARGBFloat, "S0 capture scene colour");
                sceneDepth = New(RenderTextureFormat.RFloat, "S0 capture scene depth");
                cmd.Blit(BuiltinRenderTextureType.CameraTarget, sceneColour);
            }
        }

        // The depth the frame's merged distance reads (_Depth00 as bound), on the first and on the last frame.
        private void DepthBound(CommandBuffer cmd, FieldHostRenderer r)
        {
            if (phase != Phase.Recording) return;
            int k = frames.Count;
            if (k == 0) r.RecordDepthCopy(cmd, firstDepth);
            if (k == S0Capture.H - 1) r.RecordDepthCopy(cmd, sceneDepth);
        }

        private void After(CommandBuffer cmd, FieldHostRenderer r)
        {
            if (phase != Phase.Recording) return;
            int k = frames.Count;
            if (frame.Index != firstIndex + k)
            {
                Stop("the frame core's index " + frame.Index + " is not " + (firstIndex + k));
                return;
            }
            if (k > 0 && Time.frameCount != frames[k - 1].UnityFrame + 1)
            {
                Stop("render frame " + Time.frameCount + " does not follow " + frames[k - 1].UnityFrame + " (the history would not be the previous frame's)");
                return;
            }
            frames.Add(new S0CaptureFrame
            {
                Pose = pose, Index = frame.Index, HistoryValid = frame.HistoryValid, DtUt = frame.DtUt, UnityFrame = Time.frameCount, Constants = r.Uploaded(),
            });
            posePending = false;
            if (frames.Count < S0Capture.H) return;
            outCloud = Like(r.AccumulatedColour, "S0 capture out cloud");
            outDist = Like(r.AccumulatedDistance, "S0 capture out d_c");
            outMerged = Like(r.MergedDistance, "S0 capture out merged");
            outColour = New(RenderTextureFormat.ARGBFloat, "S0 capture out colour");
            cmd.CopyTexture(r.AccumulatedColour, outCloud);
            cmd.CopyTexture(r.AccumulatedDistance, outDist);
            cmd.CopyTexture(r.MergedDistance, outMerged);
            cmd.Blit(BuiltinRenderTextureType.CameraTarget, outColour);
            // the camera's target bound again for the forward-alpha queue that follows (FieldHostRenderer.CompositePoint's contract)
            cmd.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            phase = Phase.Recorded;
        }

        private void Stop(string why)
        {
            phase = Phase.Failed;
            Failure = why;
        }

        private RenderTexture Like(RenderTexture src, string name)
        {
            var rt = new RenderTexture(src.descriptor) { name = name, filterMode = FilterMode.Point };
            rt.Create();
            owned.Add(rt);
            return rt;
        }

        private RenderTexture New(RenderTextureFormat f, string name)
        {
            var rt = new RenderTexture(width, height, 0, f, RenderTextureReadWrite.Linear) { name = name, filterMode = FilterMode.Point };
            rt.Create();
            owned.Add(rt);
            return rt;
        }

        // Reads the recorded capture back and writes it into folder. meta carries the build, the camera and the labels (its Frames, State,
        // blobs and sizes are filled here). Returns the record or null with Failure set.
        internal S0Capture Write(string folder, S0Capture meta)
        {
            if (phase != Phase.Recorded)
            {
                if (Failure == null) Failure = "nothing recorded";
                return null;
            }
            if (frames.Count == 0 || !ConsistentStart(frames[0].HistoryValid, previous.HasValue))
            {
                Failure = "the first frame has history but its previous pose was not recorded";
                Release();
                return null;
            }
            try
            {
                Directory.CreateDirectory(folder);
                S0Capture c = meta;
                c.Width = width;
                c.Height = height;
                c.FirstIndex = firstIndex;
                c.Previous = previous;
                c.State = state;
                c.Frames.Clear();
                c.Frames.AddRange(frames);
                c.Blobs.Clear();
                c.WriteRaw(folder, S0Capture.HistoryColour, histColour.graphicsFormat.ToString(), width, height, 1, Raw(histColour));
                c.WriteRaw(folder, S0Capture.HistoryDistance, histDist.graphicsFormat.ToString(), width, height, 1, Raw(histDist));
                c.WriteRaw(folder, S0Capture.Volume0, vol0.graphicsFormat.ToString(), vol0.width, vol0.height, vol0.volumeDepth, Raw(vol0));
                c.WriteRaw(folder, S0Capture.Volume1, vol1.graphicsFormat.ToString(), vol1.width, vol1.height, vol1.volumeDepth, Raw(vol1));
                c.WriteRaw(folder, S0Capture.Frame0, frame0.graphicsFormat.ToString(), frame0.width, frame0.height, frame0.volumeDepth, Raw(frame0));
                c.WriteRaw(folder, S0Capture.Frame1, frame1.graphicsFormat.ToString(), frame1.width, frame1.height, frame1.volumeDepth, Raw(frame1));
                c.WriteImage(folder, S0Capture.SceneColour, width, height, 4, Floats(sceneColour, TextureFormat.RGBAFloat));
                float[] depth = Floats(sceneDepth, TextureFormat.RFloat), first = Floats(firstDepth, TextureFormat.RFloat);
                c.WriteImage(folder, S0Capture.SceneDepth, width, height, 1, depth);
                int changed = 0;
                for (int i = 0; i < depth.Length; i++)
                    if (!depth[i].Equals(first[i])) changed++;
                c.DepthChangedPixels = changed;
                c.WriteImage(folder, S0Capture.OutColour, width, height, 4, Floats(outColour, TextureFormat.RGBAFloat));
                c.WriteImage(folder, S0Capture.OutCloud, width, height, 4, Floats(outCloud, TextureFormat.RGBAFloat));
                c.WriteImage(folder, S0Capture.OutDistance, width, height, 1, Floats(outDist, TextureFormat.RFloat));
                c.WriteImage(folder, S0Capture.OutMerged, width, height, 1, Floats(outMerged, TextureFormat.RFloat));
                c.Save(folder);
                return c;
            }
            catch (Exception e)
            {
                Failure = "writing the capture failed: " + e.GetType().Name + ": " + e.Message;
                return null;
            }
            finally
            {
                Release();
            }
        }

        // The texture's bytes in its own format (every slice of a 3D texture, in slice order).
        internal static byte[] Raw(RenderTexture rt)
        {
            int depth = rt.dimension == TextureDimension.Tex3D ? rt.volumeDepth : 1;
            AsyncGPUReadbackRequest req = AsyncGPUReadback.Request(rt, 0, 0, rt.width, 0, rt.height, 0, depth, null);
            req.WaitForCompletion();
            if (req.hasError) throw new InvalidOperationException("the readback of " + rt.name + " failed");
            var all = new List<byte>();
            for (int l = 0; l < req.layerCount; l++) all.AddRange(req.GetData<byte>(l).ToArray());
            return all.ToArray();
        }

        internal static float[] Floats(RenderTexture rt, TextureFormat f)
        {
            // an R32 float target is read in its own format: a request WITH TextureFormat.RFloat logs "'R32_SFloat' doesn't support
            // ReadPixels usage ... Async GPU readback failed" (Unity 2019.4; P09-CHECK N3) although the data arrive
            AsyncGPUReadbackRequest req = rt.format == RenderTextureFormat.RFloat && f == TextureFormat.RFloat
                ? AsyncGPUReadback.Request(rt, 0)
                : AsyncGPUReadback.Request(rt, 0, f);
            req.WaitForCompletion();
            if (req.hasError) throw new InvalidOperationException("the readback of " + rt.name + " failed");
            NativeArray<float> data = req.GetData<float>();
            return data.ToArray();
        }

        private void Release()
        {
            foreach (RenderTexture rt in owned)
                if (rt != null)
                {
                    rt.Release();
                    UnityEngine.Object.Destroy(rt);
                }
            owned.Clear();
        }

        public void Dispose()
        {
            Release();
            phase = Phase.Idle;
        }
    }
}
